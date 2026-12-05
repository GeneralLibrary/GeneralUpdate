using System.Globalization;
using System.Runtime.Versioning;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Pipeline;
using GeneralUpdate.Drivelution.Core.Utilities;
using GeneralUpdate.Drivelution.Windows.Helpers;

namespace GeneralUpdate.Drivelution.Windows.Implementation;

/// <summary>
/// Windows driver updater implementation.
/// Inherits the unified pipeline from <see cref="BaseDriverUpdater"/> and adds Windows-specific
/// permission checks, PnPUtil-based installation with driver-store aware backup and rollback,
/// device enumeration, and INF file parsing.
/// </summary>
[SupportedOSPlatform("windows")]
public class WindowsGeneralDrivelution : BaseDriverUpdater
{
    private readonly ICommandRunner _commandRunner;

    /// <summary>
    /// Initializes a new instance of the <see cref="WindowsGeneralDrivelution"/> class.
    /// </summary>
    /// <param name="validator">Driver validator.</param>
    /// <param name="backup">Driver backup manager.</param>
    /// <param name="commandRunner">Command runner for PnPUtil operations.</param>
    /// <param name="options">Configuration options (optional).</param>
    /// <param name="downloader">Network downloader for DownloadUrl scenarios (optional).</param>
    public WindowsGeneralDrivelution(
        IDriverValidator validator,
        IDriverBackup backup,
        ICommandRunner commandRunner,
        DrivelutionOptions? options = null,
        INetworkDownloader? downloader = null)
        : base(validator, backup, options, downloader)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
    }

    // ─── Pipeline overrides ────────────────────────────────────────────

    /// <inheritdoc/>
    protected override IEnumerable<IPipelineStep> GetPipelineSteps(UpdateStrategy strategy)
    {
        // Prepend Windows permission check before the default pipeline
        yield return DefaultPipelineSteps.CreatePermissionCheckStep(
            "CheckPermissions",
            () => WindowsPermissionHelper.IsAdministrator()
                ? null
                : "Administrator privileges are required for driver updates. " +
                  "Please restart the application as administrator.");

        foreach (var step in base.GetPipelineSteps(strategy))
            yield return step;
    }

    /// <inheritdoc/>
    protected override async Task InstallCoreAsync(
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var driverInfo = context.DriverInfo;
        GeneralTracer.Info($"Installing Windows driver via PnPUtil: {driverInfo.FilePath}");

        // Detect devices currently bound to this driver package before replacing it.
        var boundDevices = await FindBoundDevicesAsync(driverInfo, cancellationToken);
        if (boundDevices.Count > 0)
        {
            context.Result.StepLogs.Add(
                $"[{DateTime.Now:HH:mm:ss}] {boundDevices.Count} connected device(s) use this driver package");
            GeneralTracer.Info($"WindowsGeneralDrivelution: {boundDevices.Count} connected device(s) reference this driver.");
        }

        var result = await _commandRunner.RunAsync(
            "pnputil.exe",
            new[] { "/add-driver", driverInfo.FilePath, "/install" },
            cancellationToken);

        GeneralTracer.Info($"PnPUtil output: {result.StandardOutput.Trim()}");

        // 3010 (ERROR_SUCCESS_REBOOT_REQUIRED) = success, restart needed.
        if (result.ExitCode != 0 && result.ExitCode != PnpUtilHelper.ExitCodeRebootRequired)
        {
            GeneralTracer.Error($"PnPUtil failed (exit {result.ExitCode}): {result.StandardError}");
            throw new DriverInstallationException(
                $"PnPUtil failed with exit code {result.ExitCode}: {result.StandardError}");
        }

        // Track the newly added driver package for rollback.
        var publishedName = PnpUtilHelper.ExtractPublishedName(result.StandardOutput)
            ?? await FindPublishedNameForFileAsync(driverInfo.FilePath, cancellationToken);
        if (!string.IsNullOrEmpty(publishedName))
        {
            context.Bag["InstalledPublishedName"] = publishedName;

            // Persist for precise rollback: install_state.json in the backup dir (when one exists).
            var backupDirectory = context.Result.BackupPath;
            if (!string.IsNullOrEmpty(backupDirectory))
            {
                InstallStateStore.TrySave(new InstallState
                {
                    PublishedName = publishedName,
                    OriginalName = Path.GetFileName(driverInfo.FilePath),
                    Platform = "Windows"
                }, backupDirectory);
            }
        }

        if (PnpUtilHelper.IsRebootRequired(result.ExitCode, result.StandardOutput + result.StandardError))
        {
            context.Bag["RestartRequired"] = true;
            context.Result.StepLogs.Add($"[{DateTime.Now:HH:mm:ss}] A system restart is required to complete the installation");
        }

        // Re-enumerate devices so upgraded drivers bind without waiting for the next plug event.
        await RunPnputilQuietAsync(new[] { "/scan-devices" }, cancellationToken);
    }

    /// <inheritdoc/>
    protected override async Task<bool> VerifyInstallationAsync(
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var driverInfo = context.DriverInfo;
        try
        {
            GeneralTracer.Info($"Verifying Windows driver installation for: {driverInfo.FilePath}");

            // Prefer device-level verification: connected devices bound to this driver package.
            var boundDevices = await FindBoundDevicesAsync(driverInfo, cancellationToken);
            if (boundDevices.Count > 0)
            {
                var allOk = boundDevices.All(d => !LooksLikeProblem(d));
                GeneralTracer.Info($"Device-level verification: {boundDevices.Count} device(s), all healthy={allOk}");
                return allOk;
            }

            // Fall back to driver-store presence verification.
            var result = await _commandRunner.RunAsync(
                "pnputil.exe",
                new[] { "/enum-drivers" },
                cancellationToken);

            // Non-fatal: pnputil may fail (permissions, no drivers, etc.) but the driver
            // might still be installed correctly — don't let this trigger a rollback
            if (!result.Success)
            {
                GeneralTracer.Warn($"PnPUtil verification failed (exit {result.ExitCode}): {result.StandardError.Trim()}");
                return true;
            }

            var drivers = PnpUtilHelper.ParseEnumDrivers(result.StandardOutput);
            var driverFileName = Path.GetFileName(driverInfo.FilePath);
            var driverName = Path.GetFileNameWithoutExtension(driverInfo.FilePath);

            var isInstalled = drivers.Any(d =>
                d.PublishedName.Equals(driverFileName, StringComparison.OrdinalIgnoreCase) ||
                d.Name.Equals(driverName, StringComparison.OrdinalIgnoreCase));

            GeneralTracer.Info($"Driver verification result: {isInstalled}");
            return isInstalled;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Failed to verify driver installation - {ex.Message}");
            return true; // Non-fatal: don't block the update
        }
    }

    // ─── Backup hook: export the currently installed driver package ────

    /// <inheritdoc/>
    protected override async Task<bool> TryBackupInstalledDriverAsync(
        DriverInfo driverInfo,
        string backupDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            var installed = await GetInstalledDriversAsync(cancellationToken);
            var incomingName = Path.GetFileNameWithoutExtension(driverInfo.FilePath);
            var match = installed.FirstOrDefault(d =>
                (!string.IsNullOrEmpty(d.Name) && d.Name.Equals(incomingName, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(d.PublishedName) &&
                 d.PublishedName.Equals(Path.GetFileName(driverInfo.FilePath), StringComparison.OrdinalIgnoreCase)));

            if (match is null || string.IsNullOrEmpty(match.PublishedName))
            {
                // No match by name — nothing (relevant) installed yet; caller falls back to
                // copying the local package.
                return false;
            }

            var publishedName = match.PublishedName;
            GeneralTracer.Info($"Exporting installed driver '{publishedName}' for backup.");

            var export = await _commandRunner.RunAsync(
                "pnputil.exe",
                new[] { "/export-driver", publishedName, backupDirectory },
                cancellationToken);

            if (!export.Success)
            {
                GeneralTracer.Warn($"pnputil /export-driver failed (exit {export.ExitCode}): {export.StandardError.Trim()}");
                return false;
            }

            return Directory.GetFiles(backupDirectory, "*.*", SearchOption.AllDirectories).Length > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Failed to export installed driver: {ex.Message}");
            return false;
        }
    }

    // ─── Rollback: remove the new package, reinstall the backed-up one ─

    /// <inheritdoc/>
    public override async Task<bool> RollbackAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GeneralTracer.Info($"Rolling back Windows driver from backup: {backupPath}");

            if (!Directory.Exists(backupPath))
            {
                GeneralTracer.Error($"Backup directory not found: {backupPath}");
                return false;
            }

            var manifest = BackupManifestStore.Load(backupPath);
            var backupFiles = Directory.GetFiles(backupPath, "*.*", SearchOption.AllDirectories)
                .Where(f => !Path.GetFileName(f).Equals(BackupManifest.ManifestFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (backupFiles.Count == 0)
            {
                GeneralTracer.Warn($"No backup files found in: {backupPath}");
                return false;
            }

            var backupInfFiles = backupFiles
                .Where(f => f.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (manifest is null && backupInfFiles.Count == 0)
            {
                GeneralTracer.Warn("No INF files or manifest found in backup — nothing to reinstall.");
                return false;
            }

            // The original name shared by old and new packages (from the manifest or the backup INF).
            var originalInfName = manifest is not null && !string.IsNullOrEmpty(manifest.OriginalFilePath)
                ? Path.GetFileName(manifest.OriginalFilePath)
                : Path.GetFileName(backupInfFiles[0]);

            var installState = InstallStateStore.Load(backupPath);

            var source = manifest?.Source ?? BackupManifest.SourcePackage;
            var failures = new List<string>();

            // Step 1: remove the newly installed package(s). Prefer the exact published name
            // captured at install time (install_state.json); fall back to original-name matching.
            if (!string.IsNullOrEmpty(installState?.PublishedName))
            {
                GeneralTracer.Info($"Deleting newly installed package: {installState.PublishedName}");
                await RunPnputilQuietAsync(new[] { "/delete-driver", installState.PublishedName, "/force" }, cancellationToken);
            }
            else
            {
                await DeleteMatchingDriverPackagesAsync(originalInfName, cancellationToken);
            }

            if (source == BackupManifest.SourceInstalled)
            {
                // Step 2 (update scenario): reinstall the exported previous package so the old
                // driver binds again.
                var restoredAny = false;

                foreach (var infFile in backupInfFiles)
                {
                    try
                    {
                        GeneralTracer.Info($"Restoring driver from: {infFile}");
                        var install = await _commandRunner.RunAsync(
                            "pnputil.exe",
                            new[] { "/add-driver", infFile, "/install" },
                            cancellationToken);

                        if (install.Success || install.ExitCode == PnpUtilHelper.ExitCodeRebootRequired)
                            restoredAny = true;
                        else
                            failures.Add($"{Path.GetFileName(infFile)}: exit {install.ExitCode} {install.StandardError.Trim()}");
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{Path.GetFileName(infFile)}: {ex.Message}");
                    }
                }

                if (backupInfFiles.Count > 0 && !restoredAny)
                {
                    GeneralTracer.Error($"Windows rollback failed to reinstall any backup package: {string.Join("; ", failures)}");
                    return false;
                }

                if (failures.Count > 0)
                {
                    GeneralTracer.Error($"Windows rollback finished with partial failures: {string.Join("; ", failures)}");
                    return false;
                }

                return true;
            }

            // Fresh-install scenario: the backup holds a copy of the incoming package; deleting
            // the newly added package (step 1) fully undoes the update.
            GeneralTracer.Info("Fresh-install rollback: newly added package removed.");
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Windows driver rollback failed", ex);
            throw new DriverRollbackException($"Failed to rollback driver: {ex.Message}", ex);
        }
    }

    // ─── Installed driver inventory ────────────────────────────────────

    /// <inheritdoc/>
    public override async Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(
        CancellationToken cancellationToken = default)
    {
        var result = await _commandRunner.RunAsync(
            "pnputil.exe",
            new[] { "/enum-drivers" },
            cancellationToken);

        if (!result.Success)
        {
            GeneralTracer.Warn($"pnputil /enum-drivers failed (exit {result.ExitCode}): {result.StandardError.Trim()}");
            return new List<InstalledDriverInfo>();
        }

        return PnpUtilHelper.ParseEnumDrivers(result.StandardOutput);
    }

    // ─── Driver discovery overrides ────────────────────────────────────

    /// <inheritdoc/>
    protected override string GetDefaultSearchPattern() => "*.inf";

    /// <inheritdoc/>
    public override async Task<List<DriverInfo>> GetDriversFromDirectoryAsync(
        string directoryPath,
        string? searchPattern = null,
        CancellationToken cancellationToken = default)
    {
        var drivers = new List<DriverInfo>();

        try
        {
            GeneralTracer.Info($"Reading Windows drivers from directory: {directoryPath}");

            if (!Directory.Exists(directoryPath))
            {
                GeneralTracer.Warn($"Directory not found: {directoryPath}");
                return drivers;
            }

            var pattern = searchPattern ?? "*.inf";
            var files = Directory.GetFiles(directoryPath, pattern, SearchOption.AllDirectories);

            foreach (var filePath in files)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    var info = ParseWindowsDriverFile(filePath);
                    if (info is not null)
                        drivers.Add(info);
                }
                catch (Exception ex)
                {
                    GeneralTracer.Warn($"Failed to parse driver file: {filePath} - {ex.Message}");
                }
            }

            GeneralTracer.Info($"Loaded {drivers.Count} Windows driver(s) from directory");
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"Error reading drivers from directory: {directoryPath}", ex);
        }

        return drivers;
    }

    // ─── Private helpers ────────────────────────────────────────────────

    private async Task RunPnputilQuietAsync(string[] arguments, CancellationToken cancellationToken)
    {
        try
        {
            await _commandRunner.RunAsync("pnputil.exe", arguments, cancellationToken);
        }
        catch (Exception ex)
        {
            // Auxiliary command — never fail the pipeline because of it.
            GeneralTracer.Debug($"pnputil {string.Join(' ', arguments)} failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Finds connected devices bound to the driver package that owns <paramref name="filePath"/>'s
    /// original INF name.
    /// </summary>
    private async Task<List<InstalledDriverInfo>> FindBoundDevicesAsync(
        DriverInfo driverInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            var devicesResult = await _commandRunner.RunAsync(
                "pnputil.exe",
                new[] { "/enum-devices", "/connected" },
                cancellationToken);

            if (!devicesResult.Success)
                return new List<InstalledDriverInfo>();

            var devices = PnpUtilHelper.ParseEnumDevices(devicesResult.StandardOutput);
            var originalName = Path.GetFileName(driverInfo.FilePath);

            var driversResult = await _commandRunner.RunAsync(
                "pnputil.exe",
                new[] { "/enum-drivers" },
                cancellationToken);

            if (!driversResult.Success)
                return new List<InstalledDriverInfo>();

            var publishedNames = PnpUtilHelper
                .ParseEnumDrivers(driversResult.StandardOutput)
                .Where(d => d.PublishedName.Equals(originalName, StringComparison.OrdinalIgnoreCase) ||
                            d.Name.Equals(Path.GetFileNameWithoutExtension(originalName), StringComparison.OrdinalIgnoreCase))
                .Select(d => d.PublishedName)
                .Where(p => !string.IsNullOrEmpty(p))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return devices
                .Where(d => !string.IsNullOrEmpty(d.PublishedName) && publishedNames.Contains(d.PublishedName))
                .ToList();
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"FindBoundDevicesAsync failed: {ex.Message}");
            return new List<InstalledDriverInfo>();
        }
    }

    private static bool LooksLikeProblem(InstalledDriverInfo device)
    {
        var status = device.Status;
        return status.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
               status.Contains("Problem", StringComparison.OrdinalIgnoreCase) ||
               status.Contains("Degraded", StringComparison.OrdinalIgnoreCase) ||
               status.Contains("错误", StringComparison.Ordinal) ||
               status.Contains("问题", StringComparison.Ordinal);
    }

    private async Task<string?> FindPublishedNameForFileAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _commandRunner.RunAsync(
                "pnputil.exe",
                new[] { "/enum-drivers" },
                cancellationToken);

            if (!result.Success)
                return null;

            var originalName = Path.GetFileName(filePath);
            var match = PnpUtilHelper.ParseEnumDrivers(result.StandardOutput).FirstOrDefault(d =>
                d.PublishedName.Equals(originalName, StringComparison.OrdinalIgnoreCase) ||
                d.Name.Equals(Path.GetFileNameWithoutExtension(originalName), StringComparison.OrdinalIgnoreCase));

            return match?.PublishedName;
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"FindPublishedNameForFileAsync failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Deletes all driver-store packages whose original INF name matches, so the previous driver
    /// (reinstalled afterwards) can bind again.
    /// </summary>
    private async Task DeleteMatchingDriverPackagesAsync(
        string originalInfName,
        CancellationToken cancellationToken)
    {
        try
        {
            var enumResult = await _commandRunner.RunAsync(
                "pnputil.exe",
                new[] { "/enum-drivers" },
                cancellationToken);

            if (!enumResult.Success)
                return;

            var publishedNames = PnpUtilHelper
                .ParseEnumDrivers(enumResult.StandardOutput)
                .Where(d => d.PublishedName.Equals(originalInfName, StringComparison.OrdinalIgnoreCase))
                .Select(d => d.PublishedName)
                .ToList();

            foreach (var publishedName in publishedNames)
            {
                GeneralTracer.Info($"Deleting newly added driver package: {publishedName}");
                await RunPnputilQuietAsync(new[] { "/delete-driver", publishedName, "/force" }, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // Rollback proceeds to reinstalling the backup even if deletion fails.
            GeneralTracer.Warn($"DeleteMatchingDriverPackagesAsync failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses a Windows driver file (INF) and extracts metadata and signature info.
    /// Note: the file's own hash is NOT stored in <see cref="DriverInfo.Hash"/> — self-computed
    /// hashes validate nothing. It is recorded in Metadata for diagnostics only.
    /// </summary>
    private DriverInfo? ParseWindowsDriverFile(string filePath)
    {
        try
        {
            var driverInfo = new DriverInfo
            {
                Name = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath,
                TargetOS = "Windows",
                Architecture = Environment.Is64BitOperatingSystem ? "x64" : "x86"
            };

            // Parse INF metadata
            if (filePath.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            {
                ParseInfFile(filePath, driverInfo);
            }

            // Record the computed hash as diagnostics only — never as an integrity expectation.
            driverInfo.Metadata["ComputedSHA256"] = HashValidator
                .ComputeHashAsync(filePath, "SHA256").GetAwaiter().GetResult();

            // Extract signature info
            ExtractSignatureInfo(filePath, driverInfo);

            return driverInfo;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Failed to parse driver file: {filePath} - {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Extracts digital signature / publisher information from a signed Windows driver file.
    /// </summary>
    private static void ExtractSignatureInfo(string filePath, DriverInfo driverInfo)
    {
        if (!WindowsSignatureHelper.IsFileSigned(filePath))
            return;

        try
        {
            using var cert2 = new System.Security.Cryptography.X509Certificates.X509Certificate2(filePath);
            var subject = cert2.Subject;
            var cnIndex = subject.IndexOf("CN=", StringComparison.Ordinal);

            if (cnIndex < 0)
                return;

            var cnStart = cnIndex + 3;
            var cnEnd = subject.IndexOf(',', cnStart);

            var publisher = cnEnd > cnStart
                ? subject[cnStart..cnEnd]
                : subject[cnStart..];

            if (!string.IsNullOrEmpty(publisher))
                driverInfo.TrustedPublishers.Add(publisher);
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"Could not extract signature for {filePath}: {ex.Message}");
        }
    }

    /// <summary>
    /// Parses a Windows INF file to extract DriverVer, DriverDesc, and HardwareId.
    /// INF semantics: DriverVer lives in the [Version] section; DriverDesc and HardwareId live in
    /// model/install sections. %key% references are resolved against the [Strings] section and
    /// DriverVer dates are parsed with InvariantCulture first (INF dates are "MM/DD/YYYY").
    /// </summary>
    private static void ParseInfFile(string infPath, DriverInfo driverInfo)
    {
        try
        {
            var content = File.ReadAllText(infPath);
            var lines = content.Split('\n');

            string? currentSection = null;
            var strings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Pass 1: collect the [Strings] section so %key% references resolve everywhere.
            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(';'))
                    continue;

                if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                {
                    currentSection = trimmed[1..^1].Trim();
                    continue;
                }

                if (currentSection is not null &&
                    currentSection.Equals("Strings", StringComparison.OrdinalIgnoreCase) &&
                    TrySplitKeyValue(trimmed, out var stringKey, out var stringValue))
                {
                    strings[stringKey] = stringValue.Trim('"');
                }
            }

            // Pass 2: DriverVer (Version section only), DriverDesc and HardwareId (any section).
            currentSection = null;
            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith(';'))
                    continue;

                if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
                {
                    currentSection = trimmed[1..^1].Trim();
                    continue;
                }

                if (!TrySplitKeyValue(trimmed, out var key, out var value))
                    continue;

                var inVersionSection = currentSection is not null &&
                                       currentSection.Equals("Version", StringComparison.OrdinalIgnoreCase);

                if (inVersionSection && key.StartsWith("DriverVer", StringComparison.OrdinalIgnoreCase))
                {
                    // Format: DriverVer=MM/DD/YYYY[,a.b.c.d]
                    var parts = value.Split(',');
                    if (parts.Length > 1)
                        driverInfo.Version = parts[1].Trim();

                    if (parts.Length > 0)
                        driverInfo.ReleaseDate = ParseDriverVerDate(parts[0].Trim());
                }
                else if (string.IsNullOrEmpty(driverInfo.Description) &&
                         key.StartsWith("DriverDesc", StringComparison.OrdinalIgnoreCase))
                {
                    driverInfo.Description = ResolveStringReference(value, strings);
                }
                else if (string.IsNullOrEmpty(driverInfo.HardwareId) &&
                         (key.StartsWith("HardwareId", StringComparison.OrdinalIgnoreCase) ||
                          key.Contains("HW_ID", StringComparison.OrdinalIgnoreCase)))
                {
                    driverInfo.HardwareId = ResolveStringReference(value, strings).Trim('"');
                }
            }

            if (string.IsNullOrEmpty(driverInfo.Version))
                driverInfo.Version = "1.0.0";
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"Could not parse INF file: {infPath} - {ex.Message}");
        }
    }

    private static bool TrySplitKeyValue(string line, out string key, out string value)
    {
        var eqIdx = line.IndexOf('=');
        if (eqIdx <= 0)
        {
            key = string.Empty;
            value = string.Empty;
            return false;
        }

        key = line[..eqIdx].Trim();
        value = line[(eqIdx + 1)..].Trim();
        return true;
    }

    private static DateTime ParseDriverVerDate(string raw)
    {
        // INF DriverVer dates are "MM/DD/YYYY" (US format), regardless of the OS locale.
        if (DateTime.TryParseExact(raw, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date;

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var invariant))
            return invariant;

        if (DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out var current))
            return current;

        return default;
    }

    /// <summary>
    /// Resolves "%key%" string references using the [Strings] section values; plain values are
    /// returned with quotes stripped.
    /// </summary>
    private static string ResolveStringReference(string value, Dictionary<string, string> strings)
    {
        var trimmed = value.Trim();
        if (trimmed.StartsWith('%') && trimmed.EndsWith('%') && trimmed.Length > 2)
        {
            var key = trimmed[1..^1];
            if (strings.TryGetValue(key, out var resolved))
                return resolved;
        }

        return trimmed.Trim('"');
    }
}
