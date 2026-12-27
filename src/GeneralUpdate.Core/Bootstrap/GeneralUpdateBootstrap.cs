using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Download;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Strategy;
using GeneralUpdate.Core.Ipc;
using GeneralUpdate.Core.Differential;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Core.Network;
using GeneralUpdate.Core.Scheduling;
using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Differ;

namespace GeneralUpdate.Core;

/// <summary>
/// Unified update entry point for all application update scenarios.
/// Configure the update via fluent methods, then call <see cref="LaunchAsync"/> to execute.
/// </summary>
/// <remarks>
/// <para><b>Core flow:</b></para>
/// <para>
/// 1. <b>Configuration</b> — <see cref="SetConfig(UpdateRequest)"/> loads parameters (versions, paths, URLs).<br/>
/// 2. <b>Extension resolution</b> — <see cref="LaunchWithStrategy"/> resolves all registered
///    extension points (strategy, hooks, download components, network policies) and injects
///    them into the role strategy.<br/>
/// 3. <b>Role dispatch</b> — <see cref="AppType"/> selects the role strategy:<br/>
///    • <see cref="AppType.Client"/> — validates against server, downloads packages,
///      applies upgrade packages in-place, serializes client packages to IPC, and launches
///      the upgrade process.<br/>
///    • <see cref="AppType.Upgrade"/> — reads IPC data, applies client packages via the
///      OS pipeline, then starts the main application.<br/>
///    • <see cref="AppType.OssClient"/>/<see cref="AppType.OssUpgrade"/> — Oss-based
///      workflow for cloud storage (AliYun, AWS S3, MinIO).<br/>
/// 4. <b>Platform resolution</b> — <see cref="ClientStrategy.ResolveOsStrategy"/>
///    detects the OS and creates <c>WindowsStrategy</c>, <c>LinuxStrategy</c>, or
///    <c>MacStrategy</c> unless overridden via <c>Strategy&lt;T&gt;()</c>.<br/>
/// 5. <b>Pipeline execution</b> — the OS strategy runs <c>HashMiddleware → CompressMiddleware
///    → PatchMiddleware</c> for each update version.<br/>
/// 6. <b>App launch</b> — the OS strategy starts the updated main application.
/// </para>
/// <para><b>Extension points:</b> <see cref="AbstractBootstrap{TBootstrap, TStrategy}"/>
/// provides fluent methods for injecting custom implementations of hooks, download
/// components, network policies, and OS strategy.</para>
/// </remarks>
/// <example>
/// <para><b>Standard flow (Client):</b></para>
/// <code>
/// var result = await new GeneralUpdateBootstrap()
///     .SetSource("https://api.example.com", "my-key")
///     .SetOption(Option.AppType, AppType.Client)
///     .Hooks&lt;MyCustomHooks&gt;()
///     .LaunchAsync();
/// </code>
/// <para><b>OSS flow (Object Storage Service):</b></para>
/// <code>
/// // OssClient — only secrets in code; identity from generalupdate.manifest.json
/// var result = await new GeneralUpdateBootstrap()
///     .SetSource("https://oss.example.com/versions.json", "my-key")
///     .SetOption(Option.AppType, AppType.OssClient)
///     .Hooks&lt;MyCustomHooks&gt;()
///     .LaunchAsync();
///
/// // OssUpgrade — running from a subdirectory; pass installPath to locate
/// // generalupdate.manifest.json in the parent directory
/// var installPath = Path.GetFullPath(Path.Combine(baseDir, ".."));
/// var result = await new GeneralUpdateBootstrap()
///     .SetSource("https://oss.example.com/versions.json", "my-key",
///         installPath: installPath)
///     .SetOption(Option.AppType, AppType.OssUpgrade)
///     .Hooks&lt;MyCustomHooks&gt;()
///     .LaunchAsync();
/// </code>
/// </example>
public class GeneralUpdateBootstrap : AbstractBootstrap<GeneralUpdateBootstrap, IStrategy>
{
    private UpdateContext _configInfo = new();
    private Func<UpdateInfoEventArgs, bool>? _updatePrecheck;
    private CancellationTokenSource? _cts;
    private DiffPipelineBuilder? _diffPipelineBuilder;
    private List<string> _syncedCustomHeaders = new();

    public GeneralUpdateBootstrap()
    {
        InitializeFromEnvironment();
    }

    /// <summary>Cancel the current update operation.</summary>
    /// <remarks>
    /// Signals the internal <see cref="CancellationTokenSource"/> to request cancellation
    /// of the ongoing update workflow. After calling this method, the running strategy
    /// (e.g., <see cref="ClientStrategy"/>) will observe the cancellation
    /// token and terminate the current operation at the next safe checkpoint.
    /// A cancellation message is also written to the trace log.
    /// </remarks>
    public void Cancel()
    {
        _cts?.Cancel();
        GeneralTracer.Info("GeneralUpdateBootstrap: cancellation requested.");
    }

    /// <summary>
    /// Dispatches the update workflow based on <see cref="AppType"/>.
    /// </summary>
    /// <returns>This bootstrap instance for chaining.</returns>
    public override async Task<GeneralUpdateBootstrap> LaunchAsync()
    {
        var appType = GetOption(Option.AppType);
        _configInfo.AppType = appType;

        return appType switch
        {
            AppType.Client => await LaunchClientAsync(),
            AppType.Upgrade => await LaunchWithStrategy(new UpdateStrategy()),
            AppType.OssClient => await LaunchWithStrategy(new OssStrategy(AppType.OssClient)),
            AppType.OssUpgrade => await LaunchWithStrategy(new OssStrategy(AppType.OssUpgrade)),
            _ => await LaunchWithStrategy(new ClientStrategy())
        };
    }

    /// <summary>
    /// Confirms the health of a verifying update attempt for this installation. Call from
    /// the updated application once its business readiness checks have passed. Returns
    /// <c>false</c> when no attempt is currently verifying, it already reached a terminal
    /// outcome, or the confirmation action itself failed (journal inaccessible or the
    /// transition rejected — check the trace log to tell these apart).
    /// </summary>
    public bool ConfirmHealthy()
    {
        try
        {
            var journal = new StartupHealth.DurableUpdateAttemptStore(_configInfo.InstallPath);
            var record = journal.FindActiveAttempt();
            if (record?.Phase != StartupHealth.UpdateAttemptPhase.Verifying) return false;
            if (!journal.MarkCommitted(record.AttemptId)) return false;
            journal.CleanupAttemptArtifacts(record);
            // Report the confirmed success in the background (at-least-once through
            // the write-ahead reporter) without blocking the host's readiness call.
            _ = ReportAttemptOutcomeAsync(record, Download.Reporting.UpdateStatus.Success);
            GeneralTracer.Info($"GeneralUpdateBootstrap: attempt {record.AttemptId:N} confirmed healthy by the host.");
            return true;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("GeneralUpdateBootstrap: ConfirmHealthy failed.", ex);
            return false;
        }
    }

    private Download.Reporting.IUpdateReporter? _resolvedReporter;

    /// <summary>Reports a concluded attempt outcome (fire-and-forget; failures are logged).</summary>
    private async Task ReportAttemptOutcomeAsync(StartupHealth.DurableUpdateAttemptRecord record,
        Download.Reporting.UpdateStatus status)
    {
        if (record.ReportRecordId <= 0) return;
        var reporter = _resolvedReporter;
        if (reporter == null) return;
        try
        {
            await reporter.ReportAsync(
                new Download.Reporting.UpdateReport(record.ReportRecordId, (int)status, record.ReportRecordType),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralUpdateBootstrap: attempt outcome report failed: {ex.Message}");
        }
    }

    private async Task<GeneralUpdateBootstrap> LaunchClientAsync()
    {
        // The CTS stays alive for the bootstrap's lifetime: with polling enabled the
        // background loop keeps running after LaunchAsync returns, and Cancel() must reach it.
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            ApplyRuntimeOptions();

            // ── Network-level extensions (global, applied before any HTTP call) ──
            var sslPolicy = ResolveExtension<Security.ISslValidationPolicy>();
            if (sslPolicy != null)
            {
                Network.HttpClientProvider.SetSslValidationPolicy(sslPolicy);
            }
            var authProvider = ResolveExtension<Security.IHttpAuthProvider>();
            if (authProvider != null) Network.VersionService.SetDefaultAuthProvider(authProvider);

            var strategy = new ClientStrategy { CancellationToken = token };
            ConfigureStrategy(strategy);
            // Discover identity metadata from the install manifest BEFORE the scheduler's
            // startup recovery: a freshly-updated application relaunches without an IPC
            // contract, so _configInfo still carries the default ClientVersion here. The
            // Verifying recovery (MatchesTargetVersion) would then mistake the running
            // new version for the old one and roll the update back immediately.
            AppMetadataDiscoverer.Discover(_configInfo);
            strategy.Create(_configInfo);

            // Client-side behavioral switch (the updater path keeps its contract value).
            _configInfo.LaunchClientAfterUpdate = GetOption(Option.LaunchClientAfterUpdate);

            var diagnosticUploader = CreateDiagnosticUploader();
            strategy.DiagnosticUploader = diagnosticUploader;

            var scheduler = new UpdateScheduler(
                strategy, _configInfo,
                GetOption(Option.PollInterval),
                _configInfo.StartupHealthTimeout,
                GetOption(Option.StartupVerificationEnabled),
                ResolveExtension<Hooks.IStartupHealthHooks>(),
                token,
                diagnosticUploader);
            strategy.SetReadyCallback(scheduler.HandleReadyNotificationAsync);

            await scheduler.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            GeneralTracer.Info("LaunchClientAsync: update cancelled by caller.");
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("LaunchClientAsync failed.", ex);
            EventManager.Instance.Dispatch(this, new ExceptionEventArgs(ex, ex.Message));
        }

        return this;
    }

    private async Task<GeneralUpdateBootstrap> LaunchWithStrategy(IStrategy roleStrategy)
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            ApplyRuntimeOptions();

            // ── Network-level extensions (global, applied before any HTTP call) ──
            var sslPolicy = ResolveExtension<Security.ISslValidationPolicy>();
            if (sslPolicy != null)
            {
                Network.HttpClientProvider.SetSslValidationPolicy(sslPolicy);
            }
            var authProvider = ResolveExtension<Security.IHttpAuthProvider>();
            if (authProvider != null) Network.VersionService.SetDefaultAuthProvider(authProvider);

            ConfigureStrategy(roleStrategy);

            // Set the token before Create() so composed OS strategies inherit it.
            if (roleStrategy is Strategy.ICancellableWorkflow cancellable)
                cancellable.CancellationToken = token;

            roleStrategy.Create(_configInfo);

            // The updater process has no host configuration of its own: the diagnostic
            // endpoint rides in the contract, so apply/rollback failures upload too.
            if (roleStrategy is UpdateStrategy updateStrategy)
                updateStrategy.DiagnosticUploader = CreateDiagnosticUploader();

            await roleStrategy.ExecuteAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            GeneralTracer.Info("LaunchWithStrategy: update cancelled by caller.");
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("LaunchWithStrategy failed.", ex);
            EventManager.Instance.Dispatch(this, new ExceptionEventArgs(ex, ex.Message));
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
        }

        return this;
    }
    
    /// <summary>
    /// Applies the primary configuration object. Validates required fields, maps to
    /// the internal <see cref="UpdateContext"/>, and initialises the blacklist
    /// matcher for file exclusion during update operations.
    /// </summary>
    /// <param name="configInfo">User-facing configuration. All required fields must
    /// be set explicitly — no auto-discovery is performed. Use
    /// <see cref="SetSource"/> for the zero-config path.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap SetConfig(UpdateRequest configInfo)
    {
        configInfo.Validate();
        _configInfo = ConfigurationMapper.MapToUpdateContext(configInfo);

        // Sync custom headers to the global HTTP client so they are applied
        // to every request (Verification + Report) without manual extra setup.
        // First clear stale headers from a previous SetConfig call, then apply
        // the current ones — avoids leaking headers between bootstrap instances.
        var oldHeaders = _syncedCustomHeaders;
        _syncedCustomHeaders = new List<string>();
        foreach (var key in oldHeaders)
            HttpClientProvider.ExtraHeaders.TryRemove(key, out _);
        if (_configInfo.CustomHeaders is { Count: > 0 })
        {
            foreach (var kv in _configInfo.CustomHeaders)
            {
                HttpClientProvider.ExtraHeaders[kv.Key] = kv.Value;
                _syncedCustomHeaders.Add(kv.Key);
            }
        }

        var appType = GetOption(Option.AppType);
        if (appType != AppType.Upgrade)
        {
            // Cleanup temp directories from previous runs (older than 24h) to
            // prevent disk accumulation from crashed update processes.
            StorageManager.CleanupOldTempDirectories();
            _configInfo.TempPath = StorageManager.GetTempDirectory("upgrade_temp");
            InitBlackPolicy();
        }

        return this;
    }

    /// <summary>
    /// Load configuration from a local JSON file.
    /// </summary>
    /// <param name="filePath">
    /// Config file path.
    /// If just a filename (no directory separator), resolves relative to the current directory.
    /// Relative or absolute paths are used as-is.
    /// </param>
    /// <returns>This bootstrap instance for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="filePath"/> is <c>null</c> or whitespace.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the specified file does not exist.</exception>
    /// <exception cref="InvalidOperationException">Thrown when the JSON file cannot be deserialised into a valid <see cref="UpdateRequest"/>.</exception>
    /// <remarks>
    /// Reads the file content as UTF-8 JSON, deserialises it into a <see cref="UpdateRequest"/>
    /// using the source-generated JSON serialisation context (<see cref="JsonContext.HttpParameterJsonContext"/>),
    /// then delegates to <see cref="SetConfig(UpdateRequest)"/> for validation and mapping.
    /// </remarks>
    public GeneralUpdateBootstrap SetConfig(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentNullException(nameof(filePath));

        // Resolve filename-only paths to current directory
        var hasPathChar = filePath.Contains(Path.DirectorySeparatorChar)
                          || filePath.Contains(Path.AltDirectorySeparatorChar);
        var fullPath = hasPathChar
            ? Path.GetFullPath(filePath)
            : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, filePath);

        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Config file not found: {fullPath}");

        var json = File.ReadAllText(fullPath);
        var config = JsonSerializer.Deserialize(json, JsonContext.HttpParameterJsonContext.Default.UpdateRequest);
        if (config == null)
            throw new InvalidOperationException($"Failed to parse config file: {fullPath}");

        return SetConfig(config);
    }

    /// <summary>
    ///     Zero-config entry-point: supply only secrets. Provides sensible identity defaults
    ///     that pass <see cref="UpdateRequest.Validate"/>; the real identity metadata is
    ///     discovered later by <see cref="ClientStrategy"/> or <see cref="OssStrategy"/>
    ///     from <c>generalupdate.manifest.json</c>. Works with all <see cref="AppType"/>
    ///     modes (<c>Client</c>, <c>Upgrade</c>, <c>OssClient</c>, <c>OssUpgrade</c>).
    /// </summary>
    /// <param name="updateUrl">The remote endpoint for update validation or version config retrieval.</param>
    /// <param name="appSecretKey">The application secret key used for authentication.</param>
    /// <param name="reportUrl">Optional URL for reporting update status back to the server.</param>
    /// <param name="scheme">Optional URL scheme override (e.g. <c>"https"</c>).</param>
    /// <param name="token">Optional authentication token for API requests.</param>
    /// <param name="authScheme">Explicitly selects the HTTP authentication method. Defaults to <see cref="Security.AuthScheme.Hmac"/>.</param>
    /// <param name="basicUsername">Optional username for HTTP Basic Authentication.</param>
    /// <param name="basicPassword">Optional password for HTTP Basic Authentication.</param>
    /// <param name="installPath">
    /// Optional override for the installation root directory. When <c>null</c>,
    /// defaults to <see cref="AppDomain.CurrentDomain.BaseDirectory"/>. Set this when
    /// the current process runs from a subdirectory (e.g. the OSS upgrade process in
    /// <c>update/</c>) and <c>generalupdate.manifest.json</c> lives in the parent.
    /// </param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap SetSource(
        string updateUrl,
        string appSecretKey,
        string? reportUrl = null,
        string? scheme = null,
        string? token = null,
        Security.AuthScheme authScheme = Security.AuthScheme.Hmac,
        string? basicUsername = null,
        string? basicPassword = null,
        string? installPath = null)
    {
        var config = new UpdateRequest
        {
            UpdateUrl = updateUrl,
            AppSecretKey = appSecretKey,
            Token = token,
            Scheme = scheme,
            AuthScheme = authScheme,
            BasicUsername = basicUsername,
            BasicPassword = basicPassword,
            ReportUrl = reportUrl
        };
        if (installPath != null)
            config.InstallPath = installPath;
        return SetConfig(config);
    }

    /// <summary>
    /// Configure the <see cref="DiffPipeline"/> via a fluent builder action.
    /// If not called, a default pipeline is built with <see cref="BsdiffDiffer"/>,
    /// <see cref="DefaultDirtyMatcher"/>, <see cref="DefaultCleanMatcher"/>,
    /// and max parallelism of 2.
    /// </summary>
    public GeneralUpdateBootstrap UseDiffPipeline(Action<DiffPipelineBuilder>? configure)
    {
        var builder = new DiffPipelineBuilder();
        configure?.Invoke(builder);
        _diffPipelineBuilder = builder;
        return this;
    }

    /// <summary>
    /// Registers a pre-check callback that is invoked after update information is retrieved
    /// but before downloads begin. The callback can inspect the metadata and decide whether
    /// to proceed with or abort the update.
    /// </summary>
    /// <param name="func">A predicate that receives <see cref="UpdateInfoEventArgs"/>
    /// and returns <c>true</c> to continue or <c>false</c> to abort the update.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="func"/> is <c>null</c>.</exception>
    /// <remarks>
    /// The pre-check function is called during the client update strategy's standard workflow,
    /// immediately after version comparison and before any packages are downloaded.
    /// This allows conditional update logic, such as skipping updates under certain
    /// network conditions or user preferences.
    /// </remarks>
    public GeneralUpdateBootstrap AddListenerUpdatePrecheck(Func<UpdateInfoEventArgs, bool> func)
    {
        _updatePrecheck = func ?? throw new ArgumentNullException(nameof(func));
        return this;
    }

    // ════════════════════════════════════════════════════════════════
    // Helpers
    // ════════════════════════════════════════════════════════════════

    private void InitializeFromEnvironment()
    {
        // Read ProcessContract via AES-encrypted file IPC.
        // The Upgrade process is only ever launched by the Client — no IPC means
        // there is nothing to do. The Client's manifest.json flows through IPC,
        // so the Upgrade never needs to load one directly.
        ProcessContract? processInfo;
        try
        {
            processInfo = new EncryptedFileProcessContractProvider().Receive();
        }
        catch (Exception ex)
        {
            // Corrupted / unreadable IPC file (e.g. leftover from a crashed
            // previous run, or parallel test execution) — treat as "no IPC data".
            GeneralTracer.Warn($"Failed to read IPC process contract: {ex.Message}");
            return;
        }

        if (processInfo == null)
        {
            // Normal when running standalone (no update in progress). A locked IPC file
            // also surfaces here as null — the Warn inside IpcEncryption distinguishes it.
            GeneralTracer.Debug("InitializeFromEnvironment: no IPC process contract found, nothing to do.");
            return;
        }

        try
        {
            var encoding = !string.IsNullOrEmpty(processInfo.CompressEncoding)
                ? Encoding.GetEncoding(processInfo.CompressEncoding)
                : Encoding.UTF8;

            _configInfo = new UpdateContext
            {
                MainAppName = processInfo.AppName,
                InstallPath = processInfo.InstallPath,
                ClientVersion = processInfo.CurrentVersion,
                LastVersion = processInfo.LastVersion,
                UpdateLogUrl = processInfo.UpdateLogUrl,
                Encoding = encoding,
                Format = ParseFormat(processInfo.CompressFormat),
                DownloadTimeOut = processInfo.DownloadTimeOut,
                AppSecretKey = processInfo.AppSecretKey,
                UpdateVersions = processInfo.UpdateVersions,
                TempPath = processInfo.TempPath,
                ReportUrl = processInfo.ReportUrl,
                BackupDirectory = processInfo.BackupDirectory,
                Scheme = processInfo.Scheme,
                Token = processInfo.Token,
                AuthScheme = processInfo.AuthScheme,
                BasicUsername = processInfo.BasicUsername,
                BasicPassword = processInfo.BasicPassword,
                DriverDirectory = processInfo.DriverDirectory,
                UpdatePath = processInfo.UpdatePath,
                LaunchClientAfterUpdate = processInfo.LaunchClientAfterUpdate,
                ReportType = processInfo.ReportType,
                DiagnosticUploadEnabled = !string.IsNullOrWhiteSpace(processInfo.DiagnosticUploadUrl),
                DiagnosticUploadUrl = processInfo.DiagnosticUploadUrl,
                DiagnosticUploadHeaders = processInfo.DiagnosticUploadHeaders,
                DiagnosticUploadFormFields = processInfo.DiagnosticUploadFormFields,
                DiagnosticEventLogWindow = processInfo.DiagnosticEventLogWindowSeconds > 0
                    ? TimeSpan.FromSeconds(processInfo.DiagnosticEventLogWindowSeconds)
                    : TimeSpan.FromHours(24),
                StateDirectory = processInfo.StateDirectory,
                StartupHealthTimeout = processInfo.StartupHealthTimeoutSeconds > 0
                    ? TimeSpan.FromSeconds(processInfo.StartupHealthTimeoutSeconds)
                    : TimeSpan.FromSeconds(120),
                Files = processInfo.Files ?? BlackDefaults.DefaultFiles,
                Formats = processInfo.Formats ?? BlackDefaults.DefaultFormats,
                Directories = processInfo.Directories ?? BlackDefaults.DefaultDirectories
            };

            StorageManager.BlackMatcher = BlackMatcher.FromConfigInfo(_configInfo);
        }
        catch (Exception ex)
        {
            // Corrupted / incompatible IPC data (e.g. from a mismatched version
            // of the sender, or stale test data) — treat as "no IPC data".
            GeneralTracer.Warn($"Failed to map IPC process contract: {ex.Message}");
        }
    }

    /// <summary>
    /// Applies Option to _configInfo.
    /// Uses ??= only for values that InitializeFromEnvironment() may have already
    /// populated on the Upgrade path (Encoding, Format, DownloadTimeOut).
    /// All other options are always applied from Option — their defaults
    /// are already functionally reasonable (e.g. MaxConcurrency=3, RetryCount=3).
    /// </summary>
    private void ApplyRuntimeOptions()
    {
        // Preserve Upgrade path values set by InitializeFromEnvironment()
        _configInfo.Encoding ??= GetOption(Option.Encoding);
        _configInfo.Format = GetOption(Option.Format);
        if (_configInfo.DownloadTimeOut <= 0)
            _configInfo.DownloadTimeOut = GetOption(Option.DownloadTimeout) ?? 60;

        // bool? options: use ??= so user-configured false is preserved
        _configInfo.PatchEnabled ??= GetOption(Option.PatchEnabled);
        _configInfo.BackupEnabled ??= GetOption(Option.BackupEnabled);

        // Always apply from Option — no other code sets these before
        // ApplyRuntimeOptions() runs. Defaults are functionally reasonable.
        _configInfo.MaxConcurrency = GetOption(Option.MaxConcurrency);
        _configInfo.EnableResume = GetOption(Option.EnableResume);
        _configInfo.RetryCount = GetOption(Option.RetryCount);
        _configInfo.RetryInterval = GetOption(Option.RetryInterval);
        _configInfo.VerifyChecksum = GetOption(Option.VerifyChecksum);
        _configInfo.DiffMode = GetOption(Option.DiffMode);
        // Preserve the value the IPC contract carried over from the client (a client that
        // configured a custom window must not silently get the local default); the Option
        // only fills in when nothing was set.
        if (_configInfo.StartupHealthTimeout <= TimeSpan.Zero)
            _configInfo.StartupHealthTimeout = GetOption(Option.StartupHealthTimeout);
        if (_configInfo.StartupHealthTimeout <= TimeSpan.Zero)
            _configInfo.StartupHealthTimeout = TimeSpan.FromSeconds(120);
        // Diagnostic upload and state-directory settings come from the UpdateRequest
        // (non-functional deployment parameters travel with the configuration object,
        // not through Option). On the updater path the contract has already populated
        // them from the client process; the host-side defaults live in the property
        // initializers of UpdateConfiguration.
        if (_configInfo.DiagnosticEventLogWindow <= TimeSpan.Zero)
            _configInfo.DiagnosticEventLogWindow = TimeSpan.FromHours(24);
    }

    /// <summary>
    /// Applies all registered extensions (hooks, reporter, download components,
    /// DiffPipeline, custom OS strategy) to a role strategy. Shared by every
    /// boot path so they are always configured identically.
    /// </summary>
    private void ConfigureStrategy(IStrategy roleStrategy)
    {
        var hooks = ResolveExtension<Hooks.IUpdateHooks>() ?? new Hooks.NoOpUpdateHooks();
        roleStrategy.Hooks = hooks;

        var reporter = ResolveExtension<Download.Reporting.IUpdateReporter>() ?? CreateDefaultReporter();
        if (reporter is Download.Reporting.HttpUpdateReporter httpReporter)
            httpReporter.ReportUrl = _configInfo.ReportUrl;
        roleStrategy.Reporter = reporter;
        _resolvedReporter = reporter;

        var diffPipeline = BuildDiffPipeline();

        // Download components
        var downloadOrchestrator = ResolveExtension<Download.Abstractions.IDownloadOrchestrator>();
        var downloadPolicy = ResolveExtension<Download.Abstractions.IDownloadPolicy>();
        var downloadExecutor = ResolveExtension<Download.Abstractions.IDownloadExecutor>();

        Func<string?, Download.Abstractions.IDownloadPipeline>? downloadPipelineFactory = null;
        var downloadPipeline = ResolveExtension<Download.Abstractions.IDownloadPipeline>();
        if (downloadPipeline != null)
            downloadPipelineFactory = _ => downloadPipeline;

        switch (roleStrategy)
        {
            case ClientStrategy cs:
                cs.DownloadSource = ResolveExtension<Download.Abstractions.IDownloadSource>();
                cs.SetDiffPipeline(diffPipeline);
                if (downloadOrchestrator != null) cs.SetOrchestrator(downloadOrchestrator);
                if (downloadPolicy != null) cs.SetDownloadPolicy(downloadPolicy);
                if (downloadExecutor != null) cs.SetDownloadExecutor(downloadExecutor);
                if (downloadPipelineFactory != null) cs.SetDownloadPipelineFactory(downloadPipelineFactory);
                if (_updatePrecheck != null) cs.UseUpdatePrecheck(_updatePrecheck);
                break;

            case UpdateStrategy us:
                us.SetDiffPipeline(diffPipeline);
                us.SetReportType(_configInfo.ReportType);
                break;
        }

        // Custom OS-level strategy (registered via Strategy<T>())
        var customOsStrategy = ResolveExtension<IStrategy>();
        if (customOsStrategy != null)
        {
            switch (roleStrategy)
            {
                case ClientStrategy cs: cs.SetOsStrategy(customOsStrategy); break;
                case UpdateStrategy us: us.SetOsStrategy(customOsStrategy); break;
            }
        }
    }

    /// <summary>
    /// Creates the default write-ahead reporter: reports are first persisted into the
    /// installation's queue directory and then sent in the background, so a transient
    /// network failure never loses an update outcome. Falls back to direct HTTP reporting
    /// when the state directory cannot be created.
    /// </summary>
    private Download.Reporting.IUpdateReporter CreateDefaultReporter()
    {
        var http = new Download.Reporting.HttpUpdateReporter { ReportUrl = _configInfo.ReportUrl };
        try
        {
            var stateRoot = FileSystem.UpdateStateDirectory.ForInstall(
                _configInfo.InstallPath, _configInfo.StateDirectory);
            return new Download.Reporting.OutboxUpdateReporter(
                FileSystem.UpdateStateDirectory.ReportsDirectory(stateRoot), http);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralUpdateBootstrap: state directory unavailable, falling back to direct reporting: {ex.Message}");
            return http;
        }
    }

    /// <summary>
    /// Creates the diagnostic uploader when the host enabled diagnostic upload with a
    /// complete endpoint configuration; returns null (report-only behavior) otherwise.
    /// </summary>
    private Diagnostics.DiagnosticUploader? CreateDiagnosticUploader()
    {
        try
        {
            var stateRoot = FileSystem.UpdateStateDirectory.ForInstall(
                _configInfo.InstallPath, _configInfo.StateDirectory);
            return Diagnostics.DiagnosticUploader.TryCreate(_configInfo, stateRoot,
                (int)GeneralUpdate.Core.Strategy.OsStrategyResolver.GetPlatform());
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralUpdateBootstrap: diagnostic uploader unavailable — {ex.Message}");
            return null;
        }
    }

    private DiffPipeline BuildDiffPipeline()
    {
        if (_diffPipelineBuilder != null)
            return _diffPipelineBuilder.Build();

        return new DiffPipelineBuilder()
            .UseDiffer(GeneralDifferential.Create(DifferentialAlgorithm.Bsdiff))
            .UseCleanMatcher(new DefaultCleanMatcher())
            .UseDirtyMatcher(new DefaultDirtyMatcher())
            .WithParallelism(2)
            .WithProgress(new DiffProgressReporter(this))
            .Build();
    }

    private static Format ParseFormat(string? compressFormat)
    {
        if (string.IsNullOrWhiteSpace(compressFormat)) return Format.Zip;
        return FormatExtensions.FromExtension(compressFormat, Format.Zip);
    }

    private void InitBlackPolicy()
    {
        StorageManager.BlackMatcher = new BlackMatcher(
            BlackDefaults.CreatePolicyWithDefaults(
                _configInfo.Files,
                _configInfo.Formats,
                _configInfo.Directories
            ));
    }

    // ════════════════════════════════════════════════════════════════
    // Strategy & Events
    // ════════════════════════════════════════════════════════════════

    private GeneralUpdateBootstrap AddListener<TArgs>(Action<object, TArgs> action) where TArgs : EventArgs
    {
        if (action is null) throw new ArgumentNullException(nameof(action));
        EventManager.Instance.AddListener(action);
        return this;
    }

    /// <summary>
    /// Registers a callback for the multi-all-download-completed event, raised when all
    /// update files across all versions have been downloaded.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerMultiAllDownloadCompleted(
        Action<object, MultiAllDownloadCompletedEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for the multi-download-completed event, raised when a single
    /// version's set of files has finished downloading.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerMultiDownloadCompleted(
        Action<object, MultiDownloadCompletedEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for the multi-download-error event, raised when an error
    /// occurs during batch download.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerMultiDownloadError(
        Action<object, MultiDownloadErrorEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for download statistics events, providing real-time throughput
    /// and progress information during batch downloads.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerMultiDownloadStatistics(
        Action<object, MultiDownloadStatisticsEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for exception events raised during the update workflow.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerException(
        Action<object, ExceptionEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for the ready-to-install notification, raised when an update
    /// has been downloaded, verified and staged. Handlers may block (e.g. show a modal
    /// dialog); the scheduler waits for all handlers to return before reading
    /// <see cref="Event.UpdateReadyEventArgs.InstallNow"/>. Any handler setting it to
    /// <c>true</c> installs immediately; the default (and the outcome when a handler
    /// throws) installs at process exit. The event is raised on a background thread.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerUpdateReady(
        Action<object, Event.UpdateReadyEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for update-information events, providing version metadata
    /// retrieved from the server.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerUpdateInfo(
        Action<object, UpdateInfoEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Registers a callback for general progress events during the update process.
    /// </summary>
    /// <param name="cb">The callback to invoke.</param>
    /// <returns>This bootstrap instance for chaining.</returns>
    public GeneralUpdateBootstrap AddListenerProgress(
        Action<object, ProgressEventArgs> cb) => AddListener(cb);

    /// <summary>
    /// Batch-register an event listener implementing <see cref="IUpdateEventListener"/>.
    /// All 7 event handlers are registered at once.
    /// </summary>
    public GeneralUpdateBootstrap AddEventListener<TListener>() where TListener : IUpdateEventListener, new()
    {
        var listener = new TListener();
        AddListener<MultiAllDownloadCompletedEventArgs>((s, e) => listener.OnAllDownloadCompleted(e));
        AddListener<MultiDownloadCompletedEventArgs>((s, e) => listener.OnDownloadCompleted(e));
        AddListener<MultiDownloadErrorEventArgs>((s, e) => listener.OnDownloadError(e));
        AddListener<MultiDownloadStatisticsEventArgs>((s, e) => listener.OnDownloadStatistics(e));
        AddListener<UpdateInfoEventArgs>((s, e) => listener.OnUpdateInfo(e));
        AddListener<ExceptionEventArgs>((s, e) => listener.OnException(e));
        AddListener<ProgressEventArgs>((s, e) => listener.OnProgress(e));
        return this;
    }
}