using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Core.Scheduling;
using GeneralUpdate.Core.StartupHealth;

namespace GeneralUpdate.Core.Strategy;

/// <summary>
/// Upgrade-side update strategy. Receives process information passed from the client via encrypted IPC,
/// applies updates, and launches the main application.
/// </summary>
/// <remarks>
/// <para>
/// This strategy serves the <c>AppType.Upgrade</c> role and uses a two-layer strategy design:
/// the upper role strategy (this class) handles workflow orchestration,
/// while the lower OS-level strategy (<see cref="WindowsStrategy"/>, <see cref="LinuxStrategy"/>, <see cref="MacStrategy"/>)
/// handles platform-specific operations.
/// </para>
/// <para>
/// <b>Execution Flow:</b>
/// <list type="number">
///   <item><description>Receives the <see cref="UpdateContext"/> passed from the client via the <see cref="Create"/> method,
///   which contains already-downloaded update package paths, hash values, and other metadata.</description></item>
///   <item><description>Calls the <see cref="Hooks.IUpdateHooks.OnBeforeUpdateAsync"/> lifecycle hook,
///   allowing the caller to execute custom logic or cancel the operation before applying updates.</description></item>
///   <item><description>Delegates to the OS strategy to execute the update pipeline: processes each version through the
///   <c>Hash</c> (hash verification) → <c>Decompress</c> (extraction) → <c>Patch</c> (incremental patch) middleware chain.</description></item>
///   <item><description>Calls the <see cref="Hooks.IUpdateHooks.OnAfterUpdateAsync"/> hook to notify the caller that all updates have been applied.</description></item>
///   <item><description>Calls the <see cref="Hooks.IUpdateHooks.OnBeforeStartAppAsync"/> hook,
///   allowing the caller to perform additional operations before launching the main application
///   (such as setting executable permissions or preparing resource files).</description></item>
///   <item><description>Launches the main application (<c>MainAppName</c>) through the OS strategy.</description></item>
/// </list>
/// </para>
/// <para>
/// <b>Design Note:</b> The upgrade side does not perform version validation or download operations.
/// The client has already completed all network requests and downloads, passing results through process information.
/// The upgrade side is responsible only for applying updates and launching the application -- zero network overhead.
/// </para>
/// </remarks>
public class UpdateStrategy : IStrategy, ICancellableWorkflow
{
    private UpdateContext? _configInfo;
    private IStrategy? _osStrategy;
    private IStrategy? _customOsStrategy;
    private int? _reportTypeOverride;
    private int _reportType = 1; // 1=Upgrade(active poll), 2=Push(SignalR push)

    /// <summary>Cancellation token propagated to the underlying OS apply pipeline.</summary>
    public System.Threading.CancellationToken CancellationToken { get; set; } = System.Threading.CancellationToken.None;

    /// <summary>
    /// Gets or sets the lifecycle hooks. Injected by the bootstrap to execute custom logic at key points in the update flow.
    /// </summary>
    public Hooks.IUpdateHooks Hooks { get; set; } = new Hooks.NoOpUpdateHooks();

    /// <summary>
    /// Gets or sets the update status reporter. Injected by the bootstrap to report update progress and results to the server or caller.
    /// </summary>
    public Download.Reporting.IUpdateReporter Reporter { get; set; } = new Download.Reporting.HttpUpdateReporter();

    /// <summary>
    /// Sets a custom OS-level strategy (injected via <c>.Strategy&lt;T&gt;()</c>).
    /// When set, replaces the automatic platform detection logic in <see cref="ResolveOsStrategy"/>.
    /// </summary>
    public void SetOsStrategy(IStrategy? strategy) => _customOsStrategy = strategy;

    /// <summary>
    /// Sets the report type for status reporting. The caller (ClientStrategy) should pass the same
    /// report type it used, so the server can distinguish push-triggered updates from active polls.
    /// </summary>
    /// <param name="reportType">1 = Upgrade (active poll), 2 = Push (SignalR push). Default is 1.</param>
    public void SetReportType(int reportType)
    {
        _reportTypeOverride = _reportType = reportType;
        if (_configInfo != null) _configInfo.ReportType = reportType;
    }

    /// <summary>
    /// Initializes the upgrade-side strategy. Receives the global configuration information passed from the client
    /// and resolves the strategy instance for the current operating system.
    /// </summary>
    /// <param name="parameter">Global configuration information containing update package paths, hash values, version information, etc.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="parameter"/> is null.</exception>
    public void Create(UpdateContext parameter)
    {
        _configInfo = parameter ?? throw new ArgumentNullException(nameof(parameter));
        _reportType = _reportTypeOverride ?? parameter.ReportType;
        parameter.ReportType = _reportType;
        _osStrategy = ResolveOsStrategy();
        if (_osStrategy is AbstractStrategy abs)
        {
            if (_pendingDiffPipeline != null) abs.DiffPipeline = _pendingDiffPipeline;
            abs.Reporter = this.Reporter;
            abs.CancellationToken = CancellationToken;
        }
    }

    /// <summary>
    /// Optional diagnostic uploader: when configured (host opted in), apply and rollback
    /// failures build and persist a full diagnostic bundle (schema 3) for later upload.
    /// </summary>
    internal Diagnostics.DiagnosticUploader? DiagnosticUploader { get; set; }

    /// <summary>
    /// Executes the upgrade-side update flow. Follows the lifecycle order: pre-update hook, OS update pipeline,
    /// post-update hook, verification phase, and either guarding the new version or launching it unguarded.
    /// </summary>
    public async Task ExecuteAsync()
    {
        if (_configInfo == null) throw new InvalidOperationException("UpdateStrategy not configured.");

        var ctx = BuildUpdateContext();
        var journal = new DurableUpdateAttemptStore(_configInfo.InstallPath);
        var record = journal.FindActiveAttempt();

        try
        {
            GeneralTracer.Debug("UpdateStrategy.ExecuteAsync start.");

            if (record?.Phase == UpdateAttemptPhase.Verifying)
            {
                // Launched to roll back an update whose new version never confirmed healthy.
                _osStrategy!.Create(_configInfo);
                // A recovery relaunch hands the fenced restore to this updater: wait for the
                // recorded launcher process to exit first, or the restore trips over its
                // file locks (loaded executables cannot be overwritten on Windows).
                if (record is { LauncherPid: > 0 })
                    await WaitForProcessExitAsync(record.LauncherPid, record.OwnerStartTimeUtcTicks).ConfigureAwait(false);
                await RollBackAsync(journal, record).ConfigureAwait(false);
                return;
            }

            // Hooks: allow cancellation before applying updates
            if (!await SafeOnBeforeUpdateAsync(ctx).ConfigureAwait(false))
            {
                GeneralTracer.Info("UpdateStrategy: update cancelled by OnBeforeUpdateAsync hook.");
                return;
            }

            _osStrategy!.Create(_configInfo);

            // Journal-managed installs publish outcomes only after health confirmation.
            if (record != null && record.Phase is UpdateAttemptPhase.Ready or UpdateAttemptPhase.Installing)
                _configInfo!.SuppressPackageSuccessReports = true;

            // Wait for the launching application to exit before touching its files.
            if (record is { LauncherPid: > 0 })
                await WaitForProcessExitAsync(record.LauncherPid, record.OwnerStartTimeUtcTicks).ConfigureAwait(false);

            // Apply MainApp updates -- Client already applied Upgrade packages, IPC only has MainApp versions
            var pipelineSucceeded = true;
            if (_configInfo.UpdateVersions?.Count > 0)
            {
                GeneralTracer.Info("UpdateStrategy: applying " + _configInfo.UpdateVersions.Count +
                                   " MainApp update(s).");
                await _osStrategy.ExecuteAsync();

                // Only advance the manifest version when every package was applied
                // successfully. AbstractStrategy catches per-package failures and
                // continues the loop, so ExecuteAsync() completing is not a
                // reliable success signal on its own.
                // For custom IStrategy implementations that don't expose
                // AllPackagesSucceeded, assume success (coalesce to true)
                // since no failure was signalled via an exception.
                pipelineSucceeded = (_osStrategy as AbstractStrategy)?.AllPackagesSucceeded ?? true;
                if (pipelineSucceeded)
                {
                    WriteBackClientVersion();
                }
                else
                {
                    GeneralTracer.Warn("UpdateStrategy: one or more MainApp packages failed, " +
                                       "skipping manifest write and app launch.");
                }
            }
            else
            {
                GeneralTracer.Info("UpdateStrategy: no updates to apply, starting application directly.");
            }

            // When main app updates failed, do NOT launch the client — doing so would
            // restart it with old files, causing it to re-detect the update and loop.
            if (!pipelineSucceeded)
            {
                if (record != null && record.Phase is UpdateAttemptPhase.Ready or UpdateAttemptPhase.Installing)
                    MarkAttemptFailed(journal, record);
                var failEx = new InvalidOperationException("MainApp pipeline did not complete successfully.");
                CaptureDiagnosticFailure("Apply", Download.Reporting.FailureCategory.Apply, failEx);
                await SafeOnUpdateErrorAsync(ctx, failEx).ConfigureAwait(false);
                if (_osStrategy is not AbstractStrategy { HasReportedPackageFailures: true })
                    await SafeReportUpdateFailedAsync(ctx, failEx).ConfigureAwait(false);
                EventManager.Instance.Dispatch(this, new ExceptionEventArgs(failEx, failEx.Message));
                return;
            }

            // Hooks: after all updates applied
            await SafeOnAfterUpdateAsync(ctx).ConfigureAwait(false);

            if (record != null && record.Phase is UpdateAttemptPhase.Ready or UpdateAttemptPhase.Installing)
            {
                // Journal-managed install: enter the verifying phase and either guard the
                // new version or hand the confirmation over to it. The success report is
                // sent only after the health confirmation, not on file application.
                await VerifyNewVersionAsync(journal, record).ConfigureAwait(false);
                return;
            }

            // Report: update applied successfully — uses the first Client package's RecordId
            await SafeReportUpdateAppliedAsync(ctx).ConfigureAwait(false);

            // Hooks: before starting main app (e.g. chmod +x on Linux/macOS)
            await SafeOnBeforeStartAppAsync(ctx).ConfigureAwait(false);

            // Delegate to OS strategy: launch the main application.
            // Skip if the caller requested no-launch (e.g. maintenance windows).
            if (_configInfo.LaunchClientAfterUpdate)
            {
                if (_osStrategy is AbstractStrategy abs2)
                {
                    abs2.LaunchAppName = _configInfo.MainAppName;
                }

                await _osStrategy.StartAppAsync();
            }
            else
            {
                GeneralTracer.Info("UpdateStrategy: LaunchClientAfterUpdate=false, skipping app launch.");
            }
        }
        catch (Exception ex)
        {
            if (record != null && record.Phase is UpdateAttemptPhase.Ready or UpdateAttemptPhase.Installing)
                MarkAttemptFailed(journal, record);
            CaptureDiagnosticFailure("Update", null, ex);
            await SafeOnUpdateErrorAsync(ctx, ex).ConfigureAwait(false);
            await SafeReportUpdateFailedAsync(ctx, ex).ConfigureAwait(false);
            GeneralTracer.Error("UpdateStrategy.ExecuteAsync failed.", ex);
            EventManager.Instance.Dispatch(this, new ExceptionEventArgs(ex, ex.Message));
        }
    }

    /// <summary>
    /// Enters the verifying phase and either stays alive as the new version's guardian or
    /// hands the health confirmation over to the new version itself.
    /// </summary>
    private async Task VerifyNewVersionAsync(DurableUpdateAttemptStore journal, DurableUpdateAttemptRecord record)
    {
        // Record the post-install path inventory for exact rollback, then publish the
        // verification deadline.
        string? postInstallHash = null;
        try
        {
            postInstallHash = PostInstallPathsManifest.CreateAndPublish(
                _configInfo!.InstallPath, record.AttemptId, _configInfo.InstallPath);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: failed to record the post-install inventory: {ex.Message}");
        }

        var window = _configInfo!.StartupHealthTimeout;
        journal.MarkVerifying(record.AttemptId, window, postInstallHash,
            _configInfo.UpdateVersions?.FirstOrDefault()?.RecordId ?? 0,
            _configInfo.ReportType);
        GeneralTracer.Info($"UpdateStrategy: packages applied; attempt {record.AttemptId:N} is verifying (window {window}).");

        if (!_configInfo.LaunchClientAfterUpdate)
        {
            // No guardian: the new version confirms on its next startup (or the host does
            // it explicitly via ConfirmHealthy). The updater exits without watching.
            GeneralTracer.Info("UpdateStrategy: LaunchClientAfterUpdate=false; verification is left to the new version.");
            GeneralTracer.Dispose();
            return;
        }

        await GuardNewVersionAsync(journal, record).ConfigureAwait(false);
    }

    /// <summary>
    /// Launches the new version and stays alive as its guardian: commits the attempt when
    /// the new version confirms healthy (or exits cleanly), rolls back to the pre-update
    /// snapshot when it crashes or misses the deadline.
    /// </summary>
    private async Task GuardNewVersionAsync(DurableUpdateAttemptStore journal, DurableUpdateAttemptRecord record)
    {
        await SafeOnBeforeStartAppAsync(BuildUpdateContext()).ConfigureAwait(false);

        Process? child;
        try
        {
            if (_osStrategy is not AbstractStrategy abs)
                throw new InvalidOperationException("Guardian mode requires the built-in OS strategy.");
            child = abs.LaunchCaptured(_configInfo!.MainAppName, preferUpdatePath: false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("UpdateStrategy: failed to launch the new version.", ex);
            EventManager.Instance.Dispatch(this, new ExceptionEventArgs(ex, ex.Message));
            await RollBackAsync(journal, record).ConfigureAwait(false);
            return;
        }

        GeneralTracer.Info($"UpdateStrategy: guarding new version (PID {child!.Id}) until attempt {record.AttemptId:N} confirms.");
        while (true)
        {
            await Task.Delay(1000).ConfigureAwait(false);

            var current = TryGetAttempt(journal, record.AttemptId);
            if (current != null &&
                (current.Phase == UpdateAttemptPhase.Committed ||
                 current.Status == DurableUpdateAttemptStatus.HealthyConfirmed))
            {
                await CommitAsync(journal, current).ConfigureAwait(false);
                return;
            }

            if (child.HasExited)
            {
                // A clean exit (code 0) within the window counts as healthy for
                // launcher-style apps; any other exit is a crash.
                if (child.ExitCode == 0)
                {
                    if (!TryConfirm(journal, record.AttemptId))
                        return; // Terminal race (rollback already started) — leave the scene alone.
                    await CommitAsync(journal, TryGetAttempt(journal, record.AttemptId)!).ConfigureAwait(false);
                }
                else
                {
                    GeneralTracer.Warn($"UpdateStrategy: new version exited with code {child.ExitCode}; rolling back.");
                    await RollBackAsync(journal, record).ConfigureAwait(false);
                }
                return;
            }

            current = TryGetAttempt(journal, record.AttemptId);
            if (current != null && DateTime.UtcNow >= current.VerificationDeadline)
            {
                GeneralTracer.Warn("UpdateStrategy: verification deadline passed without a health confirmation; rolling back.");
                await RollBackAsync(journal, record, stopRunningProcess: child).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>Attempts the health confirmation; returns false when it was rejected.</summary>
    private static bool TryConfirm(DurableUpdateAttemptStore journal, Guid attemptId)
    {
        try
        {
            return journal.MarkCommitted(attemptId);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: failed to confirm attempt {attemptId:N}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Removes the attempt artifacts, reports the success and exits the updater.</summary>
    private async Task CommitAsync(DurableUpdateAttemptStore journal, DurableUpdateAttemptRecord record)
    {
        journal.CleanupAttemptArtifacts(record);
        await SafeReportUpdateAppliedAsync(BuildUpdateContext()).ConfigureAwait(false);
        await FlushReportsBeforeExitAsync().ConfigureAwait(false);
        GeneralTracer.Info($"UpdateStrategy: attempt {record.AttemptId:N} committed.");
        GeneralTracer.Dispose();
        await GracefulExit.CurrentProcessAsync();
    }

    /// <summary>
    /// Restores the pre-update snapshot (removing files the new version introduced), records
    /// the failed-version marker so the bad version is not reinstalled, reports the failure
    /// and launches the restored old version.
    /// </summary>
    private async Task RollBackAsync(DurableUpdateAttemptStore journal, DurableUpdateAttemptRecord record,
        System.Diagnostics.Process? stopRunningProcess = null)
    {
        // Re-read the record: callers may hold a snapshot taken before MarkVerifying
        // wrote the post-install paths hash, and RestoreExact needs it to remove the
        // files the new version introduced.
        try
        {
            record = journal.GetAttempt(record.AttemptId);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: could not refresh the attempt record for the rollback: {ex.Message}");
        }

        if (stopRunningProcess is { HasExited: false })
        {
            // The unhealthy new version must be stopped before its files are restored —
            // loaded files block restoration on Windows and the process may keep writing.
            GeneralTracer.Warn("UpdateStrategy: stopping the unhealthy new version before restoring.");
            await GracefulExit.ShutdownAsync(stopRunningProcess).ConfigureAwait(false);
            if (!stopRunningProcess.HasExited)
            {
                GeneralTracer.Error("UpdateStrategy: the unhealthy new version could not be stopped; preserving the snapshot for a later recovery.");
                GeneralTracer.Dispose();
                return;
            }
        }

        DurableUpdateAttemptClaim claim;
        try
        {
            claim = journal.ClaimRecovery(record.AttemptId, record.Fence);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: could not claim rollback for attempt {record.AttemptId:N}: {ex.Message}");
            // Another process may already be rolling back; exit without touching files.
            GeneralTracer.Dispose();
            return;
        }

        try
        {
            SnapshotRestorer.RestoreExact(_configInfo!.InstallPath, record);
            journal.MarkRolledBack(record.AttemptId, claim);
            journal.CleanupAttemptArtifacts(record);
            CaptureDiagnosticFailure("Verify", Download.Reporting.FailureCategory.Startup,
                new InvalidOperationException("Startup verification failed; the update was rolled back."));
            await SafeReportUpdateFailedAsync(BuildUpdateContext(),
                new InvalidOperationException("Startup verification failed; the update was rolled back.")).ConfigureAwait(false);
            GeneralTracer.Info($"UpdateStrategy: attempt {record.AttemptId:N} rolled back to the pre-update snapshot.");
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"UpdateStrategy: rollback of attempt {record.AttemptId:N} failed; preserving the scene for manual recovery.", ex);
            EventManager.Instance.Dispatch(this, new ExceptionEventArgs(ex, ex.Message)
            {
                RecordId = _configInfo?.UpdateVersions?.FirstOrDefault()?.RecordId ?? 0,
                Category = Download.Reporting.FailureCategory.Rollback
            });
            GeneralTracer.Dispose();
            return;
        }

        await FlushReportsBeforeExitAsync().ConfigureAwait(false);

        if (_configInfo!.LaunchClientAfterUpdate)
        {
            // Launch the restored (old) version; StartAppAsync also exits this updater.
            await SafeOnBeforeStartAppAsync(BuildUpdateContext()).ConfigureAwait(false);
            if (_osStrategy is AbstractStrategy abs)
                abs.LaunchAppName = _configInfo.MainAppName;
            await _osStrategy!.StartAppAsync();
        }
        else
        {
            // The host controls the restart; this updater simply exits.
            GeneralTracer.Info("UpdateStrategy: LaunchClientAfterUpdate=false; the restored old version is started by the host.");
            GeneralTracer.Dispose();
            await GracefulExit.CurrentProcessAsync();
        }
    }

    /// <summary>
    /// Drains the write-ahead report queue before the updater exits, so report sends
    /// that failed during the flow (e.g. offline) get one more chance instead of
    /// sitting in a queue nobody replays.
    /// </summary>
    private async Task FlushReportsBeforeExitAsync()
    {
        try
        {
            if (Reporter is Download.Reporting.OutboxUpdateReporter outbox)
                await outbox.ReplayAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: report replay before exit failed: {ex.Message}");
        }

        // Diagnostics get the same one-more-chance treatment: the background cycle
        // flush may never run in short-lived hosts (the exit happens before the
        // next poll tick), so drain pending bundles here before the process ends.
        try
        {
            if (DiagnosticUploader is { } uploader)
                await uploader.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: diagnostic flush before exit failed: {ex.Message}");
        }
    }

    /// <summary>Waits for the launching application to exit so its files are no longer locked.</summary>
    /// <remarks>
    /// Returns after the deadline regardless — the apply pipeline surfaces any lock error
    /// and the failure path restores the snapshot.
    /// </remarks>
    /// <summary>
    /// Waits until the recorded launcher process exits. The pid alone is not an identity:
    /// operating systems recycle pids quickly, so the wait compares the process start time
    /// against the start time recorded at claim time — a mismatch means the original
    /// launcher exited and a different process merely inherited its pid, and waiting out
    /// the full budget would needlessly delay the apply or rollback.
    /// </summary>
    private static async Task WaitForProcessExitAsync(int pid, long ownerStartUtcTicks)
    {
        var deadline = DateTime.UtcNow + UpdateScheduler.LauncherExitWait;
        GeneralTracer.Info($"UpdateStrategy: waiting for the launching process {pid} to exit.");
        while (DateTime.UtcNow < deadline)
        {
            if (!DurableUpdateAttemptStore.IsOwnerAlive(pid, ownerStartUtcTicks))
                break;
            await Task.Delay(250).ConfigureAwait(false);
        }
        GeneralTracer.Info("UpdateStrategy: launcher wait finished; proceeding with the apply.");
    }

    private static void MarkAttemptFailed(DurableUpdateAttemptStore journal, DurableUpdateAttemptRecord record)
    {
        try
        {
            journal.MarkFailed(record.AttemptId);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: failed to mark attempt {record.AttemptId:N} as failed: {ex.Message}");
        }
    }

    private static DurableUpdateAttemptRecord? TryGetAttempt(DurableUpdateAttemptStore journal, Guid attemptId)
    {
        try
        {
            return journal.GetAttempt(attemptId);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"UpdateStrategy: failed to read attempt {attemptId:N}: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Persists a diagnostic bundle for one failure, when the host enabled diagnostic
    /// upload. Never throws — diagnostics must not affect the update flow.
    /// </summary>
    private void CaptureDiagnosticFailure(string phase, Download.Reporting.FailureCategory? category, Exception? exception)
    {
        Diagnostics.DiagnosticCapture.Capture(DiagnosticUploader, "UpdateStrategy", new Diagnostics.DiagnosticFailureContext
        {
            Phase = phase,
            Category = (int?)category,
            RecordId = _configInfo?.UpdateVersions?.FirstOrDefault()?.RecordId,
            RecordType = _configInfo?.ReportType,
            ClientVersion = _configInfo?.ClientVersion ?? string.Empty,
            TargetVersion = _configInfo?.LastVersion ?? string.Empty,
            ExceptionType = exception?.GetType().Name,
            Message = exception?.Message,
        });
    }

    private DiffPipeline? _pendingDiffPipeline;

    /// <summary>
    /// Sets the differential patch pipeline on the underlying OS-level strategy for parallel patch application.
    /// </summary>
    /// <param name="diffPipeline">The differential pipeline instance. If <c>null</c>, clears the pending pipeline.</param>
    public void SetDiffPipeline(DiffPipeline? diffPipeline)
    {
        if (_osStrategy is AbstractStrategy abs)
            abs.DiffPipeline = diffPipeline;
        else
            _pendingDiffPipeline = diffPipeline;
    }

    /// <summary>
    /// Starts the main application. Delegates to the underlying OS strategy for platform-specific application launch logic.
    /// </summary>
    public async Task StartAppAsync()
    {
        if (_osStrategy != null)
            await _osStrategy.StartAppAsync();
    }

    #region Helpers

    private IStrategy ResolveOsStrategy()
        => OsStrategyResolver.Resolve(_customOsStrategy);

    private Hooks.HookContext BuildUpdateContext()
        => GeneralUpdate.Core.Hooks.HookContext.Create(_configInfo, AppType.Upgrade);

    private Task<bool> SafeOnBeforeUpdateAsync(Hooks.HookContext ctx)
        => SafeHook.RunBoolAsync(this, "UpdateStrategy", "OnBeforeUpdateAsync", () => Hooks.OnBeforeUpdateAsync(ctx));

    private Task SafeOnAfterUpdateAsync(Hooks.HookContext ctx)
        => SafeHook.RunAsync(this, "UpdateStrategy", "OnAfterUpdateAsync", () => Hooks.OnAfterUpdateAsync(ctx));

    private Task SafeOnBeforeStartAppAsync(Hooks.HookContext ctx)
        => SafeHook.RunAsync(this, "UpdateStrategy", "OnBeforeStartAppAsync", () => Hooks.OnBeforeStartAppAsync(ctx));

    private Task SafeOnUpdateErrorAsync(Hooks.HookContext ctx, Exception error)
        => SafeHook.RunAsync(this, "UpdateStrategy", "OnUpdateErrorAsync", () => Hooks.OnUpdateErrorAsync(ctx, error));

    private async Task SafeReportUpdateAppliedAsync(Hooks.HookContext ctx)
    {
        try
        {
            var recordId = _configInfo?.UpdateVersions?.FirstOrDefault()?.RecordId ?? 0;
            if (_reportType == 2 && recordId <= 0) return;
            await Reporter
                .ReportAsync(new Download.Reporting.UpdateReport(recordId,
                    (int)Download.Reporting.UpdateStatus.Success, _reportType)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Report UpdateApplied failed: {ex.Message}");
        }
    }

    private async Task SafeReportUpdateFailedAsync(Hooks.HookContext ctx, Exception error)
    {
        try
        {
            var recordId = _configInfo?.UpdateVersions?.FirstOrDefault()?.RecordId ?? 0;
            if (_reportType == 2 && recordId <= 0) return;
            await Reporter
                .ReportAsync(new Download.Reporting.UpdateReport(recordId,
                    (int)Download.Reporting.UpdateStatus.Failure, _reportType)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Report UpdateFailed failed: {ex.Message}");
        }
    }

    /// <summary>
    /// After the main-app update pipeline completes, writes the new <c>ClientVersion</c>
    /// back to <c>generalupdate.manifest.json</c> in the client's install directory so the
    /// next poll cycle starts from the correct version.
    /// </summary>
    private void WriteBackClientVersion()
    {
        // Use the latest version from the applied update list; fall back to LastVersion
        // (which covers the single-package / full-update case).
        var latestVersion = _configInfo?.UpdateVersions?.LastOrDefault()?.Version
                            ?? _configInfo?.LastVersion;
        if (string.IsNullOrEmpty(latestVersion)) return;

        try
        {
            ManifestInfo.TryUpdateVersion(
                _configInfo!.InstallPath,
                clientVersion: latestVersion);
            GeneralTracer.Info(
                $"UpdateStrategy: ClientVersion updated to {latestVersion} in manifest.");
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn(
                $"UpdateStrategy: failed to write back ClientVersion: {ex.Message}");
        }
    }

    #endregion
}