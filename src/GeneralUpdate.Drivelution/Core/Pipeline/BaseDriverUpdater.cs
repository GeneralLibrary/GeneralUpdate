using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace GeneralUpdate.Drivelution.Core.Pipeline;

/// <summary>
/// Abstract base class for platform-specific driver updaters.
/// Provides the unified update pipeline with download, version check, retry, timeout, progress
/// reporting, automatic rollback, restart orchestration, and backup maintenance. The rollback
/// runs whenever an update fails, is interrupted or cancelled after its install step began.
/// Subclasses implement <see cref="InstallCoreAsync"/>, <see cref="GetInstalledDriversAsync"/>
/// and optionally override verify/backup/rollback hooks.
/// </summary>
public abstract class BaseDriverUpdater : IGeneralDrivelution
{
    /// <summary>
    /// Driver validator instance.
    /// </summary>
    protected readonly IDriverValidator _validator;

    /// <summary>
    /// Driver backup instance.
    /// </summary>
    protected readonly IDriverBackup _backup;

    /// <summary>
    /// Resolved configuration options (never null).
    /// </summary>
    protected readonly DrivelutionOptions _options;

    /// <summary>
    /// Optional network downloader (required only when DownloadUrl is used).
    /// </summary>
    protected readonly INetworkDownloader? _downloader;

    /// <summary>
    /// Initializes a new instance of the <see cref="BaseDriverUpdater"/> class.
    /// </summary>
    /// <param name="validator">Driver validator for integrity, signature, and compatibility checks.</param>
    /// <param name="backup">Driver backup manager.</param>
    /// <param name="options">Configuration options (optional).</param>
    /// <param name="downloader">Network downloader for DownloadUrl scenarios (optional).</param>
    protected BaseDriverUpdater(
        IDriverValidator validator,
        IDriverBackup backup,
        DrivelutionOptions? options = null,
        INetworkDownloader? downloader = null)
    {
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _backup = backup ?? throw new ArgumentNullException(nameof(backup));
        _options = options ?? new DrivelutionOptions();
        _downloader = downloader;
    }

    // ─── IGeneralDrivelution Implementation ────────────────────────────

    /// <inheritdoc/>
    public event Action<string>? OnStepStarted;

    /// <inheritdoc/>
    public event Action<string>? OnStepCompleted;

    /// <inheritdoc/>
    public event Action<UpdateResult>? OnUpdateCompleted;

    /// <inheritdoc/>
    public async Task<UpdateResult> UpdateAsync(
        DriverInfo driverInfo,
        UpdateStrategy strategy,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = new UpdateResult
        {
            StartTime = DateTime.UtcNow,
            Status = UpdateStatus.NotStarted,
            IsDryRun = strategy.DryRun
        };

        result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Starting driver update for {driverInfo.Name} v{driverInfo.Version}");

        var context = new PipelineContext(driverInfo, strategy, result, _options, progress)
        {
            BackupInstalledDriverHook = (driver, dir, ct) => TryBackupInstalledDriverAsync(driver, dir, ct)
        };

        // Timeout: strategy wins, otherwise options default.
        var timeoutSeconds = strategy.TimeoutSeconds > 0
            ? strategy.TimeoutSeconds
            : _options.DefaultTimeoutSeconds;

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));

        // ForceUpdate: the user cancellation token is deliberately not linked — timeout still applies.
        var honorUserCancellation = !strategy.ForceUpdate;
        using var linkedCts = honorUserCancellation
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token);

        if (strategy.ForceUpdate && cancellationToken.IsCancellationRequested)
        {
            // Already cancelled before the run started — respect it, nothing has happened yet.
            result.Success = false;
            result.Status = UpdateStatus.Cancelled;
            result.Error = BuildCancelError(timeoutSeconds);
            result.EndTime = DateTime.UtcNow;
            return result;
        }

        // Per-call retry policy: strategy values win, options provide defaults.
        var retryPolicy = RetryPolicy.FromStrategy(strategy, _options);

        int stepCount = 0;
        try
        {
            GeneralTracer.Info($"Starting driver update: {driverInfo.Name} v{driverInfo.Version} " +
                              $"(timeout={timeoutSeconds}s, retries={retryPolicy.MaxRetries}, mode={strategy.Mode}, dryRun={strategy.DryRun})");

            var steps = GetPipelineSteps(strategy)
                .Where(s => s.ShouldExecute(context))
                .ToList();
            stepCount = steps.Count;
            var totalSteps = stepCount;
            int stepIndex = 0;
            int executedSteps = 0;
            PipelineResult? lastStepResult = null;
            var skipped = false;

            foreach (var step in steps)
            {
                stepIndex++;
                OnStepStarted?.Invoke(step.StepName);

                progress?.Report(new UpdateProgress
                {
                    CurrentStatus = UpdateStatus.Updating,
                    StepName = step.StepName,
                    Percentage = (int)((float)(stepIndex - 1) / Math.Max(totalSteps, 1) * 100),
                    Message = $"Running: {step.StepName}",
                    StepIndex = stepIndex - 1,
                    TotalSteps = totalSteps
                });

                // Execute step with retry on transient failures
                try
                {
                    lastStepResult = await retryPolicy.ExecuteAsync(
                        ct => step.ExecuteAsync(context, ct),
                        linkedCts.Token);
                }
                catch (OperationCanceledException)
                {
                    var userCancelled = honorUserCancellation && cancellationToken.IsCancellationRequested;
                    result.Success = false;
                    result.Status = userCancelled ? UpdateStatus.Cancelled : UpdateStatus.Failed;

                    if (userCancelled)
                    {
                        result.Error = BuildCancelError(timeoutSeconds);
                        result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] CANCELLED by user at step '{step.StepName}'");
                        GeneralTracer.Info($"Driver update cancelled by user: {driverInfo.Name}");
                    }
                    else
                    {
                        result.Error = BuildTimeoutError(timeoutSeconds);
                        result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] TIMEOUT: operation exceeded {timeoutSeconds}s");
                        GeneralTracer.Error($"Driver update timed out: {driverInfo.Name}");
                    }

                    // The step was cut short; what the update had changed so far is undone.
                    await TryRollbackAsync(context, result, strategy);

                    result.EndTime = DateTime.UtcNow;
                    return result;
                }
                catch (Exception ex)
                {
                    // A step that throws failed just like one that returns Fail, and gets the
                    // same rollback. The exception itself still reaches the handler below, so
                    // the error it carries is what gets reported.
                    result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] FAILED at step '{step.StepName}': {ex.Message}");
                    await TryRollbackAsync(context, result, strategy);
                    throw;
                }

                executedSteps++;

                if (lastStepResult.Skipped)
                {
                    skipped = true;
                    result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] SKIPPED at step '{step.StepName}': {lastStepResult.ErrorMessage}");
                    break;
                }

                if (!lastStepResult.Success)
                {
                    result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] FAILED at step '{step.StepName}': {lastStepResult.ErrorMessage}");
                    break;
                }

                result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Step '{step.StepName}' completed");
                OnStepCompleted?.Invoke(step.StepName);
            }

            if (skipped)
            {
                result.Success = true;
                result.Status = UpdateStatus.Skipped;
                result.Message = lastStepResult?.ErrorMessage ?? "Update skipped";
                result.InstalledVersion = driverInfo.Version;
                GeneralTracer.Info($"Driver update skipped: {driverInfo.Name}. {result.Message}");
            }
            else if (executedSteps == 0)
            {
                // No steps ran at all (e.g. everything filtered) — nothing happened.
                result.Success = true;
                result.Status = strategy.DryRun
                    ? UpdateStatus.DryRunCompleted
                    : UpdateStatus.Succeeded;
                result.Message = "No pipeline steps were executed";
            }
            else if (lastStepResult?.Success == true)
            {
                result.Success = true;
                result.InstalledVersion = driverInfo.Version;
                result.Message = "Driver update completed successfully";
                result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Update completed successfully");
                GeneralTracer.Info($"Driver update completed successfully: {driverInfo.Name}");

                if (strategy.DryRun)
                {
                    result.Status = UpdateStatus.DryRunCompleted;
                    result.Message = "Dry run completed - no changes were made";
                    result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Dry run completed - no changes were made");
                }
                else
                {
                    result.RestartRequired = GetRestartRequired(context) || strategy.RestartMode == RestartMode.Immediate;

                    await HandleRestartAsync(strategy, result);
                    await CleanupBackupsAsync(context, result);

                    result.Status = result.RestartRequired ? UpdateStatus.RestartRequired : UpdateStatus.Succeeded;
                }
            }
            else
            {
                result.Success = false;
                result.Status = UpdateStatus.Failed;

                if (lastStepResult?.ErrorMessage is not null)
                {
                    result.Error = new ErrorInfo
                    {
                        Type = ErrorType.InstallationFailed,
                        Code = "ERR_PIPELINE",
                        Message = lastStepResult.ErrorMessage,
                        Details = lastStepResult.Exception?.ToString() ?? lastStepResult.ErrorMessage,
                        StackTrace = lastStepResult.Exception?.StackTrace,
                        Timestamp = DateTime.UtcNow
                    };
                }

                // A failed step gets the update rolled back from its backup.
                if (await TryRollbackAsync(context, result, strategy))
                {
                    result.Status = UpdateStatus.RolledBack;
                }
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"Driver update failed at a pipeline step: {ex}", ex);
            result.Success = false;
            result.Status = UpdateStatus.Failed;
            result.Error = MapExceptionToErrorInfo(ex);
            result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] ERROR: {ex.Message}");
        }
        finally
        {
            // The update is over, whatever its outcome: retention may take the backup again.
            context.BackupRetention?.Dispose();
            context.BackupRetention = null;

            result.EndTime = DateTime.UtcNow;
            GeneralTracer.Info($"Driver update finished. Duration={result.DurationMs}ms, Success={result.Success}, Status={result.Status}");

            progress?.Report(new UpdateProgress
            {
                CurrentStatus = result.Status,
                StepName = result.Success ? "Completed" : "Failed",
                Percentage = 100,
                Message = result.Success ? result.Message : result.Error?.Message ?? "Failed",
                StepIndex = stepCount,
                TotalSteps = stepCount
            });

            OnUpdateCompleted?.Invoke(result);
        }

        return result;
    }

    /// <inheritdoc/>
    public virtual async Task<UpdateResult> UpdateIfNeededAsync(
        DriverInfo driverInfo,
        UpdateStrategy? strategy = null,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        strategy ??= new UpdateStrategy();
        strategy.Mode = UpdateMode.Incremental;
        return await UpdateAsync(driverInfo, strategy, progress, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> ValidateAsync(
        DriverInfo driverInfo,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!File.Exists(driverInfo.FilePath))
            {
                GeneralTracer.Error($"Driver file not found: {driverInfo.FilePath}");
                return false;
            }

            if (!string.IsNullOrEmpty(driverInfo.Hash))
            {
                if (!await _validator.ValidateIntegrityAsync(
                        driverInfo.FilePath, driverInfo.Hash, driverInfo.HashAlgorithm, cancellationToken))
                {
                    return false;
                }
            }

            if (DefaultPipelineSteps.HasTrustedSigners(driverInfo, _options))
            {
                if (!await _validator.ValidateSignatureAsync(
                        driverInfo.FilePath,
                        driverInfo.TrustedPublishers,
                        _options.TrustedCertificateThumbprints,
                        cancellationToken))
                {
                    return false;
                }
            }

            return await _validator.ValidateCompatibilityAsync(driverInfo, cancellationToken);
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Driver validation failed", ex);
            return false;
        }
    }

    /// <inheritdoc/>
    public async Task<bool> BackupAsync(
        DriverInfo driverInfo,
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var ok = await _backup.BackupAsync(driverInfo.FilePath, backupPath, cancellationToken);
            if (ok)
            {
                var manifest = new BackupManifest
                {
                    DriverName = driverInfo.Name,
                    DriverVersion = driverInfo.Version,
                    Source = BackupManifest.SourcePackage,
                    OriginalFilePath = driverInfo.FilePath,
                    Platform = CompatibilityChecker.GetCurrentOS()
                };
                BackupManifestStore.Save(manifest, backupPath);
            }

            return ok;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Driver backup failed", ex);
            return false;
        }
    }

    /// <inheritdoc/>
    public virtual async Task<bool> RollbackAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GeneralTracer.Info($"Rolling back from: {backupPath}");

            if (!Directory.Exists(backupPath))
            {
                GeneralTracer.Error($"Backup directory not found: {backupPath}");
                return false;
            }

            // Generic manifest-driven restore: copy each backed-up file back to its original
            // location. Platform updaters override this for driver-store aware rollback.
            var manifest = BackupManifestStore.Load(backupPath);
            if (manifest is null)
            {
                GeneralTracer.Warn($"No backup manifest found in: {backupPath}");
                return false;
            }

            var originalDir = Path.GetDirectoryName(manifest.OriginalFilePath);
            if (string.IsNullOrEmpty(originalDir))
            {
                GeneralTracer.Error($"Cannot determine restore target from '{manifest.OriginalFilePath}'.");
                return false;
            }

            foreach (var entry in manifest.Files)
            {
                var sourcePath = Path.Combine(backupPath, entry.RelativePath);
                var targetPath = Path.Combine(originalDir, entry.RelativePath);

                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.Copy(sourcePath, targetPath, overwrite: true);
                GeneralTracer.Info($"Restored {entry.RelativePath}");
            }

            return true;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Rollback failed", ex);
            return false;
        }
    }

    /// <inheritdoc/>
    public abstract Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(CancellationToken cancellationToken = default);

    /// <inheritdoc/>
    public virtual Task<List<BackupManifest>> ListBackupsAsync(string? backupRoot = null, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(backupRoot ?? _options.DefaultBackupPath);
        return Task.Run(() => BackupManifestStore.List(root), cancellationToken);
    }

    /// <inheritdoc/>
    public virtual Task<int> PurgeBackupsAsync(string? backupRoot = null, int? keep = null, CancellationToken cancellationToken = default)
    {
        var root = Path.GetFullPath(backupRoot ?? _options.DefaultBackupPath);
        var keepCount = keep ?? _options.BackupsToKeep;
        return Task.Run(() => BackupManifestStore.Purge(root, keepCount), cancellationToken);
    }

    /// <inheritdoc/>
    public virtual async Task<List<DriverInfo>> GetDriversFromDirectoryAsync(
        string directoryPath,
        string? searchPattern = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var drivers = new List<DriverInfo>();

            if (!Directory.Exists(directoryPath))
            {
                GeneralTracer.Warn($"Directory not found: {directoryPath}");
                return drivers;
            }

            var pattern = searchPattern ?? GetDefaultSearchPattern();
            var files = Directory.GetFiles(directoryPath, pattern, SearchOption.AllDirectories);

            foreach (var file in files)
            {
                try
                {
                    var driverInfo = ParseDriverFromFile(file);
                    if (driverInfo is not null)
                        drivers.Add(driverInfo);
                }
                catch (Exception ex)
                {
                    GeneralTracer.Debug($"Skipping file {file}: {ex.Message}");
                }
            }

            return drivers;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public virtual async Task<BatchUpdateResult> BatchUpdateAsync(
        IEnumerable<DriverInfo> drivers,
        UpdateStrategy strategy,
        BatchMode mode = BatchMode.Sequential,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // Higher priority first; OrderBy is stable so equal priorities keep input order.
        var driverList = drivers
            .Select((driver, index) => (Driver: driver, Index: index))
            .OrderByDescending(x => strategy.Priority + (x.Driver.Metadata.TryGetValue("Priority", out var p) && int.TryParse(p, out var pi) ? pi : 0))
            .ThenBy(x => x.Index)
            .Select(x => x.Driver)
            .ToList();

        var result = new BatchUpdateResult { Results = new List<DriverUpdateEntry>(driverList.Count) };
        var startTime = DateTime.UtcNow;
        int completed = 0;

        var maxDop = Math.Max(1, strategy.MaxDegreeOfParallelism);
        if (mode == BatchMode.Sequential)
            maxDop = 1;

        GeneralTracer.Info($"Starting batch update: {driverList.Count} driver(s), mode={mode}, maxDop={maxDop}");

        if (maxDop == 1)
        {
            for (int i = 0; i < driverList.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var driver = driverList[i];

                progress?.Report(new UpdateProgress
                {
                    CurrentStatus = UpdateStatus.NotStarted,
                    StepName = $"Batch [{i + 1}/{driverList.Count}]",
                    Percentage = (int)((float)i / driverList.Count * 100),
                    Message = $"Starting: {driver.Name}",
                    StepIndex = i,
                    TotalSteps = driverList.Count
                });

                var updateResult = await UpdateAsync(driver, strategy, cancellationToken: cancellationToken);

                completed++;
                progress?.Report(new UpdateProgress
                {
                    CurrentStatus = updateResult.Status,
                    StepName = $"Batch [{i + 1}/{driverList.Count}]",
                    Percentage = (int)((float)completed / driverList.Count * 100),
                    Message = updateResult.Success ? $"OK: {driver.Name}" : $"FAIL: {driver.Name}",
                    StepIndex = i,
                    TotalSteps = driverList.Count
                });

                result.Results.Add(new DriverUpdateEntry
                {
                    DriverInfo = driver,
                    Success = updateResult.Success,
                    Result = updateResult
                });
            }
        }
        else
        {
            using var gate = new SemaphoreSlim(maxDop);
            var tasks = driverList.Select(async (driver, index) =>
            {
                await gate.WaitAsync(cancellationToken);
                try
                {
                    var updateResult = await UpdateAsync(driver, strategy, cancellationToken: cancellationToken);

                    var currentCompleted = Interlocked.Increment(ref completed);
                    progress?.Report(new UpdateProgress
                    {
                        CurrentStatus = updateResult.Status,
                        StepName = $"Batch [{currentCompleted}/{driverList.Count}]",
                        Percentage = (int)((float)currentCompleted / driverList.Count * 100),
                        Message = updateResult.Success ? $"OK: {driver.Name}" : $"FAIL: {driver.Name}",
                        StepIndex = index,
                        TotalSteps = driverList.Count
                    });

                    return new DriverUpdateEntry
                    {
                        DriverInfo = driver,
                        Success = updateResult.Success,
                        Result = updateResult
                    };
                }
                finally
                {
                    gate.Release();
                }
            }).ToList();

            var entries = await Task.WhenAll(tasks);
            result.Results.AddRange(entries);
        }

        result.SucceededCount = result.Results.Count(r => r.Success);
        result.FailedCount = result.Results.Count(r => !r.Success);
        result.AllSucceeded = result.FailedCount == 0;
        result.Duration = DateTime.UtcNow - startTime;

        GeneralTracer.Info($"Batch update completed: {result.SucceededCount} OK, {result.FailedCount} failed, " +
                          $"duration={result.Duration.TotalSeconds:F1}s");

        return result;
    }

    // ─── Abstract / Virtual Members ────────────────────────────────────

    /// <summary>
    /// Platform-specific driver installation logic. Subclasses must implement this.
    /// Steps communicate through the context bag (e.g. set <c>RestartRequired</c>).
    /// </summary>
    /// <param name="context">Pipeline context.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="DriverInstallationException">Thrown when installation fails.</exception>
    protected abstract Task InstallCoreAsync(
        PipelineContext context,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the ordered pipeline steps for the given strategy.
    /// Subclasses can override to insert platform-specific steps (e.g., permission check).
    /// </summary>
    /// <param name="strategy">Update strategy.</param>
    /// <returns>Ordered pipeline steps.</returns>
    protected virtual IEnumerable<IPipelineStep> GetPipelineSteps(UpdateStrategy strategy)
    {
        if (_downloader is not null)
            yield return DefaultPipelineSteps.CreateDownloadStep(_downloader);

        yield return DefaultPipelineSteps.CreateVersionCheckStep(GetInstalledDriversAsync);
        yield return DefaultPipelineSteps.CreateValidateStep(_validator);
        yield return DefaultPipelineSteps.CreateBackupStep(_backup);
        yield return DefaultPipelineSteps.CreateInstallStep(InstallCoreAsync);
        yield return DefaultPipelineSteps.CreateVerifyStep(VerifyInstallationAsync);
    }

    /// <summary>
    /// Post-install verification. Default implementation always returns true.
    /// Subclasses can override to provide platform-specific verification.
    /// </summary>
    protected virtual Task<bool> VerifyInstallationAsync(
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(true);
    }

    /// <summary>
    /// Platform hook invoked by the backup step: exports the currently installed driver package
    /// into the given directory. Returns false when unsupported or no installed driver matches —
    /// the pipeline then backs up the local package files instead.
    /// </summary>
    protected virtual Task<bool> TryBackupInstalledDriverAsync(
        DriverInfo driverInfo,
        string backupDirectory,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(false);
    }

    /// <summary>
    /// Returns the default file search pattern for the current platform.
    /// </summary>
    protected virtual string GetDefaultSearchPattern() => "*.*";

    /// <summary>
    /// Parses driver information from a file. Subclasses should override for platform-specific formats.
    /// Note: the returned DriverInfo must NOT set <see cref="DriverInfo.Hash"/> from the file itself —
    /// self-computed hashes validate nothing. Use <see cref="DriverInfo.Metadata"/> if needed.
    /// </summary>
    protected virtual DriverInfo? ParseDriverFromFile(string filePath)
    {
        return new DriverInfo
        {
            Name = Path.GetFileNameWithoutExtension(filePath),
            FilePath = filePath,
            Version = "1.0.0"
        };
    }

    // ─── Events ────────────────────────────────────────────────────────

    /// <summary>
    /// Raises <see cref="OnStepStarted"/>.
    /// </summary>
    protected virtual void RaiseStepStarted(string stepName) => OnStepStarted?.Invoke(stepName);

    /// <summary>
    /// Raises <see cref="OnStepCompleted"/>.
    /// </summary>
    protected virtual void RaiseStepCompleted(string stepName) => OnStepCompleted?.Invoke(stepName);

    /// <summary>
    /// Raises <see cref="OnUpdateCompleted"/>.
    /// </summary>
    protected virtual void RaiseUpdateCompleted(UpdateResult result) => OnUpdateCompleted?.Invoke(result);

    // ─── Helpers ───────────────────────────────────────────────────────

    private bool GetRestartRequired(PipelineContext context)
    {
        return context.Bag.TryGetValue("RestartRequired", out var value) && value is true;
    }

    private async Task HandleRestartAsync(UpdateStrategy strategy, UpdateResult result)
    {
        if (strategy.RestartMode == RestartMode.None)
            return;

        try
        {
            var restarted = await RestartHelper.HandleRestartAsync(
                strategy.RestartMode,
                _options.RestartCallback,
                _options.RestartPromptCallback,
                delaySeconds: 30,
                message: result.RestartRequired
                    ? "Driver update requires a system restart to complete."
                    : $"Driver update completed; restart configured for {driverModeName(strategy.RestartMode)}.",
                CancellationToken.None);

            if (restarted)
            {
                result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Restart initiated ({strategy.RestartMode})");
            }
            else if (strategy.RestartMode == RestartMode.Prompt && _options.RestartPromptCallback is not null)
            {
                // The consumer asked the user and the user postponed — keep the flag set so the
                // application can surface a "restart pending" banner later.
                result.RestartRequired = true;
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Restart handling failed: {ex.Message}");
            result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] WARNING: restart handling failed - {ex.Message}");
        }
    }

    private static string driverModeName(RestartMode mode) => mode.ToString();

    /// <summary>
    /// Undoes an update that failed, was interrupted or cancelled once its install step had
    /// begun, from the backup the update made. Returns whether the rollback succeeded; a
    /// rollback that itself throws is traced and reported as a failed one, so it never hides
    /// the failure that caused it.
    /// </summary>
    private async Task<bool> TryRollbackAsync(PipelineContext context, UpdateResult result, UpdateStrategy strategy)
    {
        if (strategy.DryRun || !context.InstallStarted)
            return false;

        var backupPath = result.BackupPath;
        if (string.IsNullOrEmpty(backupPath) && context.Bag.TryGetValue("BackupPath", out var bagPath))
            backupPath = bagPath?.ToString();
        if (string.IsNullOrEmpty(backupPath))
        {
            GeneralTracer.Warn($"Cannot roll back the driver update of {context.DriverInfo.Name}: no backup was made.");
            return false;
        }

        result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Attempting rollback");
        GeneralTracer.Warn($"Rolling back the driver update of {context.DriverInfo.Name} from {backupPath}.");

        try
        {
            // A fresh token: the linked one may be cancelled by the very timeout being handled.
            if (await RollbackAsync(backupPath, CancellationToken.None))
            {
                result.RolledBack = true;
                result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Rollback completed");
                GeneralTracer.Info($"Rollback of the driver update of {context.DriverInfo.Name} completed.");
                return true;
            }

            GeneralTracer.Error(
                $"Rollback of the driver update of {context.DriverInfo.Name} failed; the system may be left with a partially applied update.");
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"Rollback of the driver update of {context.DriverInfo.Name} threw an exception.", ex);
        }

        result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Rollback failed");
        return false;
    }

    private async Task CleanupBackupsAsync(PipelineContext context, UpdateResult result)
    {
        if (!_options.AutoCleanupBackups)
            return;

        try
        {
            var root = DefaultPipelineSteps.ResolveBackupRoot(context);
            var purged = BackupManifestStore.Purge(root, _options.BackupsToKeep);
            if (purged > 0)
                result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Cleaned up {purged} old backup(s)");
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Backup cleanup failed: {ex.Message}");
        }

        await Task.CompletedTask;
    }

    private static ErrorInfo BuildTimeoutError(int timeoutSeconds) => new()
    {
        Type = ErrorType.Timeout,
        Code = "ERR_TIMEOUT",
        Message = $"Driver update timed out after {timeoutSeconds} seconds.",
        CanRetry = true,
        SuggestedResolution = "Increase the timeout value in UpdateStrategy.TimeoutSeconds or in DrivelutionOptions.DefaultTimeoutSeconds.",
        Timestamp = DateTime.UtcNow
    };

    private static ErrorInfo BuildCancelError(int timeoutSeconds) => new()
    {
        Type = ErrorType.UserCancelled,
        Code = "ERR_CANCELLED",
        Message = "Driver update was cancelled by the user.",
        CanRetry = true,
        SuggestedResolution = "The operation was cancelled; start it again if this was not intended.",
        Timestamp = DateTime.UtcNow
    };

    /// <summary>
    /// Maps an exception to a structured <see cref="ErrorInfo"/> object.
    /// </summary>
    protected virtual ErrorInfo MapExceptionToErrorInfo(Exception ex)
    {
        return new ErrorInfo
        {
            Code = ex switch
            {
                DriverPermissionException => "ERR_PERM",
                DriverValidationException => "ERR_VALID",
                DriverInstallationException dex => dex.CanRetry ? "ERR_INSTALL_RETRY" : "ERR_INSTALL",
                DriverBackupException => "ERR_BACKUP",
                DriverRollbackException => "ERR_ROLLBACK",
                TimeoutException => "ERR_TIMEOUT",
                OperationCanceledException => "ERR_CANCELLED",
                _ => "ERR_UNKNOWN"
            },
            Type = ex switch
            {
                DriverPermissionException => ErrorType.PermissionDenied,
                DriverValidationException => ErrorType.HashValidationFailed,
                DriverBackupException => ErrorType.BackupFailed,
                DriverRollbackException => ErrorType.RollbackFailed,
                TimeoutException => ErrorType.Timeout,
                OperationCanceledException => ErrorType.UserCancelled,
                _ => ErrorType.Unknown
            },
            Message = ex.Message,
            Details = ex.ToString(),
            StackTrace = ex.StackTrace,
            Timestamp = DateTime.UtcNow,
            CanRetry = ex switch
            {
                DriverInstallationException die => die.CanRetry,
                CommandExecutionException cex => cex.CanRetry,
                OperationCanceledException => true,
                _ => false
            },
            SuggestedResolution = GetSuggestedResolution(ex)
        };
    }

    private static string GetSuggestedResolution(Exception ex)
    {
        return ex switch
        {
            DriverPermissionException => "Restart the application with administrator/root privileges.",
            DriverValidationException dv => $"Check the driver file integrity and retry. Details: {dv.Message}",
            DriverInstallationException => "Verify the driver is compatible with your system and try again.",
            TimeoutException => "Increase the timeout value in UpdateStrategy.TimeoutSeconds or in DrivelutionOptions.DefaultTimeoutSeconds.",
            OperationCanceledException => "The operation was cancelled; start it again if this was not intended.",
            _ => "Check logs for details and retry."
        };
    }
}
