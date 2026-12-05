using System.Diagnostics;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Network;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace GeneralUpdate.Drivelution.Core.Pipeline;

/// <summary>
/// Built-in pipeline step implementations for the standard driver update flow.
/// </summary>
internal static class DefaultPipelineSteps
{
    /// <summary>
    /// Creates the download step: fetches the driver package when only a DownloadUrl is supplied.
    /// </summary>
    public static IPipelineStep CreateDownloadStep(INetworkDownloader downloader)
    {
        return new DelegateStep("Download",
            shouldExecute: context =>
                !context.Strategy.DryRun &&
                (string.IsNullOrEmpty(context.DriverInfo.FilePath) || !File.Exists(context.DriverInfo.FilePath)) &&
                (!string.IsNullOrEmpty(context.DriverInfo.DownloadUrl) || context.DriverInfo.MirrorUrls.Count > 0),
            execute: async (context, ct) =>
            {
                context.Result.Status = UpdateStatus.Downloading;
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Downloading driver package");

                var driver = context.DriverInfo;
                var request = new NetworkDownloadRequest
                {
                    Url = driver.DownloadUrl,
                    MirrorUrls = driver.MirrorUrls.Count > 0 ? driver.MirrorUrls : null,
                    TargetDirectory = Path.GetFullPath(context.Options.DownloadDirectory),
                    // Server-supplied hash validates the downloaded package (self-computed hashes are ignored).
                    ExpectedSha256 = IsSha256(driver.HashAlgorithm) && !string.IsNullOrWhiteSpace(driver.Hash)
                        ? driver.Hash
                        : null,
                    Resume = true
                };

                var progress = context.Progress;
                IProgress<double>? downloadProgress = null;
                if (progress is not null)
                {
                    downloadProgress = new Progress<double>(fraction =>
                        progress.Report(new UpdateProgress
                        {
                            CurrentStatus = UpdateStatus.Downloading,
                            StepName = "Download",
                            Percentage = (int)fraction,
                            Message = $"Downloading {Path.GetFileName(driver.DownloadUrl)}: {fraction:F0}%",
                            StepIndex = 0,
                            TotalSteps = 0
                        }));
                }

                var downloadedPath = await downloader.DownloadAsync(request, downloadProgress, ct);
                driver.FilePath = downloadedPath;
                context.Bag["DownloadedFilePath"] = downloadedPath;

                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Downloaded to {downloadedPath}");
                return PipelineResult.Ok();
            });
    }

    /// <summary>
    /// Creates the version check step: in Incremental mode, skips the update when the installed
    /// driver version is equal or newer.
    /// </summary>
    public static IPipelineStep CreateVersionCheckStep(
        Func<CancellationToken, Task<List<InstalledDriverInfo>>> installedLookup)
    {
        return new DelegateStep("CheckVersion",
            shouldExecute: context => context.Strategy.Mode == UpdateMode.Incremental,
            execute: async (context, ct) =>
            {
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Checking installed driver version");

                var driver = context.DriverInfo;
                var installed = await installedLookup(ct);
                var match = FindInstalledMatch(installed, driver);

                if (match is null)
                {
                    context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] No installed driver matches '{driver.Name}' — proceeding with install");
                    return PipelineResult.Ok();
                }

                context.Result.PreviousVersion = match.Version;
                context.Bag["PreviousVersion"] = match.Version;
                context.Bag["PreviousInstalled"] = match;

                if (!Semver.TryParse(driver.Version, out var newVersion) || !Semver.TryParse(match.Version, out var installedVersion))
                {
                    // Unparseable versions: fall through and update (safe default — version info is unreliable).
                    context.Result.StepLogs.Add(
                        $"[{DateTime.Now:HH:mm:ss}] Version compare unavailable (new='{driver.Version}', installed='{match.Version}') — proceeding with install");
                    return PipelineResult.Ok();
                }

                if (newVersion > installedVersion)
                {
                    context.Result.StepLogs.Add(
                        $"[{DateTime.Now:HH:mm:ss}] New version {newVersion} > installed {installedVersion} — proceeding with install");
                    return PipelineResult.Ok();
                }

                GeneralTracer.Info($"Version check: installed {installedVersion} is equal/newer than {newVersion}; skipping.");
                context.Result.StepLogs.Add(
                    $"[{DateTime.Now:HH:mm:ss}] Installed version {installedVersion} >= {newVersion} — update skipped");
                return PipelineResult.Skip($"Installed version {installedVersion} is equal or newer than {newVersion}.");
            });
    }

    /// <summary>
    /// Wraps a platform permission check with the ForceTerminateOnPermissionFailure policy:
    /// fail the pipeline when forced, warn and continue otherwise.
    /// </summary>
    /// <param name="stepName">Step name for logs/progress.</param>
    /// <param name="check">Returns an error message when the permission check fails, null when it passes.</param>
    public static IPipelineStep CreatePermissionCheckStep(
        string stepName,
        Func<string?> check)
    {
        return new DelegateStep(stepName,
            execute: (context, ct) =>
            {
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Running permission check ({stepName})");

                var error = check();
                if (error is null)
                    return Task.FromResult(PipelineResult.Ok());

                if (context.Options.ForceTerminateOnPermissionFailure)
                {
                    context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Permission check failed: {error}");
                    return Task.FromResult(PipelineResult.Fail(error));
                }

                GeneralTracer.Warn($"Permission check failed but ForceTerminateOnPermissionFailure=false — continuing. {error}");
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] WARNING: permission check failed (continuing): {error}");
                return Task.FromResult(PipelineResult.Ok());
            });
    }

    /// <summary>
    /// Creates the validate step: checks file existence, hash integrity, signature, and compatibility.
    /// Debug-only skip switches are honored only inside a debug session.
    /// </summary>
    public static IPipelineStep CreateValidateStep(IDriverValidator validator)
    {
        return new DelegateStep("Validate", async (context, ct) =>
        {
            var driver = context.DriverInfo;
            var strategy = context.Strategy;

            context.Result.Status = UpdateStatus.Validating;
            context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Validating driver");

            // File existence check (a downloaded package has already been placed at FilePath).
            if (!File.Exists(driver.FilePath))
            {
                GeneralTracer.Error($"Driver file not found: {driver.FilePath}");
                return PipelineResult.Fail($"Driver file not found: {driver.FilePath}");
            }

            // Hash validation. The skip switch is debug-session-only.
            var skipHash = strategy.SkipHashValidation && context.Options.DebugModeSkipHash && Debugger.IsAttached;
            if (strategy.SkipHashValidation && !skipHash)
            {
                var reason = !context.Options.DebugModeSkipHash
                    ? "DrivelutionOptions.DebugModeSkipHash is disabled"
                    : "no debugger is attached";
                GeneralTracer.Warn($"SkipHashValidation ignored ({reason}).");
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] WARNING: SkipHashValidation ignored ({reason})");
            }

            if (!skipHash && !string.IsNullOrEmpty(driver.Hash))
            {
                if (!await validator.ValidateIntegrityAsync(
                        driver.FilePath, driver.Hash, driver.HashAlgorithm, ct))
                {
                    return PipelineResult.Fail("Driver hash validation failed");
                }
            }

            // Signature validation. The skip switch is debug-session-only.
            var skipSignature = strategy.SkipSignatureValidation && context.Options.DebugModeSkipSignature && Debugger.IsAttached;
            if (strategy.SkipSignatureValidation && !skipSignature)
            {
                var reason = !context.Options.DebugModeSkipSignature
                    ? "DrivelutionOptions.DebugModeSkipSignature is disabled"
                    : "no debugger is attached";
                GeneralTracer.Warn($"SkipSignatureValidation ignored ({reason}).");
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] WARNING: SkipSignatureValidation ignored ({reason})");
            }

            // Signature validation runs whenever signer trust is configured for the driver — in
            // its own publisher list, or in the options for this platform. Trust that is
            // configured but never consulted would silently accept every package.
            var trustOnlyInOptions = driver.TrustedPublishers.Count == 0 && HasTrustedSigners(driver, context.Options);
            if (!skipSignature && HasTrustedSigners(driver, context.Options))
            {
                if (trustOnlyInOptions)
                {
                    GeneralTracer.Info("Signature validation uses the signer trust from DrivelutionOptions; the driver lists no publishers of its own.");
                    context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Signature validation uses the trust configured in the options");
                }

                if (!await validator.ValidateSignatureAsync(
                        driver.FilePath,
                        driver.TrustedPublishers,
                        context.Options.TrustedCertificateThumbprints,
                        ct))
                {
                    return PipelineResult.Fail("Driver signature validation failed");
                }
            }

            // Compatibility check
            if (!await validator.ValidateCompatibilityAsync(driver, ct))
            {
                return PipelineResult.Fail(
                    $"Driver is not compatible with the current platform. " +
                    $"Target: {driver.TargetOS} {driver.Architecture}, " +
                    $"Current: {CompatibilityChecker.GetCurrentOS()} {CompatibilityChecker.GetCurrentArchitecture()}");
            }

            return PipelineResult.Ok();
        });
    }

    /// <summary>
    /// Creates the backup step: backs up the current (installed when supported, otherwise local)
    /// driver and writes a manifest describing the backup contents.
    /// </summary>
    public static IPipelineStep CreateBackupStep(IDriverBackup backup)
    {
        return new DelegateStep("Backup",
            shouldExecute: context => context.Strategy.RequireBackup && !context.Strategy.DryRun,
            execute: async (context, ct) =>
            {
                context.Result.Status = UpdateStatus.BackingUp;
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Creating backup");

                var root = ResolveBackupRoot(context);
                var backupDirectory = Path.Combine(
                    root,
                    $"backup_{SanitizeFileName(context.DriverInfo.Name)}_{DateTime.Now:yyyyMMddHHmmss}");
                Directory.CreateDirectory(backupDirectory);

                // Prefer an export of the currently installed driver (full package from the driver
                // store); fall back to copying the local package files.
                var exportedInstalled = await (context.BackupInstalledDriverHook?.Invoke(
                    context.DriverInfo, backupDirectory, ct) ?? Task.FromResult(false));
                bool backedUp;
                string source;

                if (exportedInstalled)
                {
                    backedUp = true;
                    source = BackupManifest.SourceInstalled;
                    context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Exported currently installed driver package");
                }
                else
                {
                    backedUp = await backup.BackupAsync(context.DriverInfo.FilePath, backupDirectory, ct);
                    source = BackupManifest.SourcePackage;
                }

                if (!backedUp)
                {
                    return PipelineResult.Fail("Failed to create driver backup");
                }

                // From here on a rollback may need this backup, so retention must leave it alone
                // while the update runs. Pinned before the manifest goes in — the manifest is
                // what makes a backup eligible for a purge — so there is no gap in between.
                context.BackupRetention = BackupManifestStore.Pin(backupDirectory);

                WriteManifest(context, backupDirectory, source);

                context.Result.BackupPath = backupDirectory;
                context.Bag["BackupPath"] = backupDirectory;
                context.Bag["BackupSource"] = source;
                GeneralTracer.Info($"Backup created at: {backupDirectory} (source={source})");
                return PipelineResult.Ok();
            });
    }

    /// <summary>
    /// Creates the install step: delegates to the platform-specific InstallCoreAsync method.
    /// </summary>
    public static IPipelineStep CreateInstallStep(
        Func<PipelineContext, CancellationToken, Task> installCore)
    {
        return new DelegateStep("Install",
            shouldExecute: context => !context.Strategy.DryRun,
            execute: async (context, ct) =>
            {
                context.Result.Status = UpdateStatus.Updating;
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Installing driver");
                context.InstallStarted = true;

                await installCore(context, ct);

                return PipelineResult.Ok();
            });
    }

    /// <summary>
    /// Creates the verify step. When <see cref="UpdateStrategy.FailOnVerificationFailure"/> is set,
    /// a failed verification fails the update (triggering rollback); otherwise it only logs a warning.
    /// </summary>
    public static IPipelineStep CreateVerifyStep(
        Func<PipelineContext, CancellationToken, Task<bool>> verifyCore)
    {
        return new DelegateStep("Verify",
            shouldExecute: context => !context.Strategy.DryRun,
            execute: async (context, ct) =>
            {
                context.Result.Status = UpdateStatus.Verifying;
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Verifying installation");

                var verified = await verifyCore(context, ct);

                if (verified)
                    return PipelineResult.Ok();

                if (context.Strategy.FailOnVerificationFailure)
                {
                    GeneralTracer.Error("Driver installation verification failed (FailOnVerificationFailure=true)");
                    context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] Verification failed");
                    return PipelineResult.Fail("Driver installation verification failed");
                }

                // Non-fatal: log warning but don't fail the whole update
                GeneralTracer.Warn("Driver installation verification returned false");
                context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] WARNING: Verification inconclusive");
                return PipelineResult.Ok();
            });
    }

    // ─── Helpers ───────────────────────────────────────────────────────

    private static bool IsSha256(string hashAlgorithm) =>
        hashAlgorithm.Equals("SHA256", StringComparison.OrdinalIgnoreCase) ||
        hashAlgorithm.Equals("SHA-256", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether any signer trust is configured for a driver: its own publisher list, or the trust
    /// the options hold for the current platform — certificate thumbprints on Windows, GPG keys
    /// on Linux. Signature validation has nothing to check against otherwise.
    /// </summary>
    internal static bool HasTrustedSigners(DriverInfo driver, DrivelutionOptions options) =>
        driver.TrustedPublishers.Count > 0
        || (OperatingSystem.IsWindows() && options.TrustedCertificateThumbprints.Count > 0)
        || (OperatingSystem.IsLinux() && options.TrustedGpgKeys.Count > 0);

    internal static InstalledDriverInfo? FindInstalledMatch(List<InstalledDriverInfo> installed, DriverInfo driver)
    {
        InstalledDriverInfo? byName = installed.FirstOrDefault(d =>
            d.Name.Equals(driver.Name, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(d.PublishedName) &&
             (d.PublishedName.Equals(Path.GetFileName(driver.FilePath), StringComparison.OrdinalIgnoreCase) ||
              d.PublishedName.Equals(Path.GetFileNameWithoutExtension(driver.FilePath), StringComparison.OrdinalIgnoreCase))));

        return byName;
    }

    internal static string ResolveBackupRoot(PipelineContext context)
    {
        var root = !string.IsNullOrWhiteSpace(context.Strategy.BackupPath)
            ? context.Strategy.BackupPath
            : context.Options.DefaultBackupPath;
        return Path.GetFullPath(root);
    }

    internal static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? "driver" : sanitized;
    }

    private static void WriteManifest(PipelineContext context, string backupDirectory, string source)
    {
        try
        {
            var manifest = new BackupManifest
            {
                DriverName = context.DriverInfo.Name,
                DriverVersion = context.DriverInfo.Version,
                Source = source,
                OriginalFilePath = context.DriverInfo.FilePath,
                Platform = CompatibilityChecker.GetCurrentOS(),
                Files = EnumerateManifestFiles(backupDirectory)
            };

            BackupManifestStore.Save(manifest, backupDirectory);
        }
        catch (Exception ex)
        {
            // The backup files exist; a missing manifest must not fail the update.
            GeneralTracer.Warn($"Backup step: failed to write manifest. {ex.Message}");
        }
    }

    private static List<BackupFileEntry> EnumerateManifestFiles(string backupDirectory)
    {
        var files = new List<BackupFileEntry>();
        foreach (var file in Directory.GetFiles(backupDirectory, "*.*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file).Equals(BackupManifest.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                continue;

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            files.Add(new BackupFileEntry
            {
                RelativePath = Path.GetRelativePath(backupDirectory, file),
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant(),
                Size = stream.Length
            });
        }

        return files;
    }
}

/// <summary>
/// Lightweight step implementation using delegates.
/// </summary>
internal sealed class DelegateStep : IPipelineStep
{
    private readonly Func<PipelineContext, CancellationToken, Task<PipelineResult>> _execute;
    private readonly Func<PipelineContext, bool> _shouldExecute;

    public string StepName { get; }

    public DelegateStep(
        string stepName,
        Func<PipelineContext, CancellationToken, Task<PipelineResult>> execute,
        Func<PipelineContext, bool>? shouldExecute = null)
    {
        StepName = stepName;
        _execute = execute;
        _shouldExecute = shouldExecute ?? (_ => true);
    }

    public bool ShouldExecute(PipelineContext context) => _shouldExecute(context);

    public Task<PipelineResult> ExecuteAsync(PipelineContext context, CancellationToken cancellationToken)
        => _execute(context, cancellationToken);
}
