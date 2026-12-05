using System.Runtime.Versioning;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Pipeline;
using GeneralUpdate.Drivelution.Core.Utilities;
using GeneralUpdate.Drivelution.Linux.Helpers;

namespace GeneralUpdate.Drivelution.Linux.Implementation;

/// <summary>
/// Linux driver updater implementation.
/// Inherits the unified pipeline from <see cref="BaseDriverUpdater"/> and adds Linux-specific
/// root permission check, kernel module installation through /lib/modules (+depmod) with
/// DKMS support, .deb/.rpm package installation with dependency repair, and module parsing.
/// </summary>
/// <remarks>
/// Rollback semantics: backups produced from the installed module (Source=installed) are restored
/// into /lib/modules followed by depmod+modprobe; package-based backups of fresh installs remove
/// the newly installed module/package instead.
/// </remarks>
[SupportedOSPlatform("linux")]
public class LinuxGeneralDrivelution : BaseDriverUpdater
{
    private readonly ICommandRunner _commandRunner;

    /// <summary>
    /// Initializes a new instance of the <see cref="LinuxGeneralDrivelution"/> class.
    /// </summary>
    /// <param name="validator">Driver validator.</param>
    /// <param name="backup">Driver backup manager.</param>
    /// <param name="commandRunner">Command runner for Linux operations.</param>
    /// <param name="options">Configuration options (optional).</param>
    /// <param name="downloader">Network downloader for DownloadUrl scenarios (optional).</param>
    public LinuxGeneralDrivelution(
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
        yield return DefaultPipelineSteps.CreatePermissionCheckStep(
            "CheckRoot",
            () => LinuxPermissionHelper.IsRoot()
                ? null
                : "Root privileges are required for driver updates. " +
                  "Please run this application with sudo or as root.");

        foreach (var step in base.GetPipelineSteps(strategy))
            yield return step;
    }

    /// <inheritdoc/>
    protected override async Task InstallCoreAsync(
        PipelineContext context,
        CancellationToken cancellationToken)
    {
        var driverInfo = context.DriverInfo;
        GeneralTracer.Info($"Installing Linux driver: {driverInfo.FilePath}");

        if (Directory.Exists(driverInfo.FilePath) &&
            File.Exists(Path.Combine(driverInfo.FilePath, "dkms.conf")))
        {
            await InstallDriverUsingDkmsAsync(context, driverInfo.FilePath, cancellationToken);
        }
        else
        {
            var extension = Path.GetExtension(driverInfo.FilePath).ToLowerInvariant();

            switch (extension)
            {
                case ".ko":
                    await InstallKernelModuleAsync(context, driverInfo.FilePath, cancellationToken);
                    break;
                case ".deb":
                    await InstallDebPackageAsync(driverInfo.FilePath, cancellationToken);
                    break;
                case ".rpm":
                    await InstallRpmPackageAsync(driverInfo.FilePath, cancellationToken);
                    break;
                default:
                    throw new DriverInstallationException(
                        $"Unsupported Linux driver format: '{extension}'. " +
                        "Supported formats: .ko, .deb, .rpm, and DKMS source trees (dkms.conf).");
            }
        }

        GeneralTracer.Info("Linux driver installation completed");
    }

    // ─── Backup hook: preserve the currently installed module file ─────

    /// <inheritdoc/>
    protected override async Task<bool> TryBackupInstalledDriverAsync(
        DriverInfo driverInfo,
        string backupDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            var extension = Path.GetExtension(driverInfo.FilePath).ToLowerInvariant();
            if (extension != ".ko")
                return false;

            var release = await GetKernelReleaseAsync(cancellationToken);
            var updatesDir = $"/lib/modules/{release}/updates";
            var moduleFileName = Path.GetFileName(driverInfo.FilePath);
            var installedModulePath = Path.Combine(updatesDir, moduleFileName);

            if (!File.Exists(installedModulePath))
                return false; // fresh install; caller falls back to copying the local package

            Directory.CreateDirectory(backupDirectory);
            var target = Path.Combine(backupDirectory, moduleFileName);
            File.Copy(installedModulePath, target, overwrite: true);
            GeneralTracer.Info($"Exported installed module '{installedModulePath}' for backup.");
            return true;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Failed to export installed module: {ex.Message}");
            return false;
        }
    }

    // ─── Rollback: restore the previous module / remove fresh installs ──

    /// <inheritdoc/>
    public override async Task<bool> RollbackAsync(
        string backupPath,
        CancellationToken cancellationToken = default)
    {
        try
        {
            GeneralTracer.Info($"Rolling back Linux driver from backup: {backupPath}");

            if (!Directory.Exists(backupPath))
            {
                GeneralTracer.Error($"Backup directory not found: {backupPath}");
                return false;
            }

            var manifest = BackupManifestStore.Load(backupPath);
            var installState = InstallStateStore.Load(backupPath);
            var backupFiles = Directory.GetFiles(backupPath, "*.*", SearchOption.AllDirectories)
                .Where(f => !Path.GetFileName(f).Equals(BackupManifest.ManifestFileName, StringComparison.OrdinalIgnoreCase) &&
                            !Path.GetFileName(f).Equals(InstallState.InstallStateFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (backupFiles.Count == 0)
            {
                GeneralTracer.Warn($"No backup files found in: {backupPath}");
                return false;
            }

            var source = manifest?.Source ?? BackupManifest.SourcePackage;

            // ── DKMS install: remove the built/installed module set first ──
            if (!string.IsNullOrEmpty(installState?.DkmsModule))
            {
                try
                {
                    GeneralTracer.Info($"Removing DKMS module: {installState.DkmsModule} {installState.DkmsVersion}");
                    await _commandRunner.RunOrThrowAsync(
                        "dkms",
                        new[] { "remove", "-m", installState.DkmsModule, "-v", installState.DkmsVersion, "--all" },
                        cancellationToken);

                    var dkmsSourceDir = $"/usr/src/{installState.DkmsModule}-{installState.DkmsVersion}";
                    if (Directory.Exists(dkmsSourceDir))
                    {
                        Directory.Delete(dkmsSourceDir, recursive: true);
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    GeneralTracer.Error($"DKMS rollback failed: {ex.Message}");
                    return false;
                }
            }
            var release = await GetKernelReleaseAsync(cancellationToken);
            var updatesDir = $"/lib/modules/{release}/updates";
            var failures = new List<string>();

            // ── .deb backup: reinstall the old package (downgrade) or remove the fresh one ──
            foreach (var debFile in backupFiles.Where(f => f.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (source == BackupManifest.SourceInstalled)
                    {
                        GeneralTracer.Info($"Downgrading to backed-up package: {debFile}");
                        await _commandRunner.RunOrThrowAsync("dpkg", new[] { "-i", debFile }, cancellationToken);
                    }
                    else
                    {
                        var packageName = await GetDebPackageNameAsync(debFile, cancellationToken);
                        if (!string.IsNullOrEmpty(packageName))
                        {
                            GeneralTracer.Info($"Removing freshly installed package: {packageName}");
                            await RunQuietAsync("dpkg", new[] { "-r", packageName }, cancellationToken);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(debFile)}: {ex.Message}");
                }
            }

            // ── .rpm backup ──
            foreach (var rpmFile in backupFiles.Where(f => f.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    if (source == BackupManifest.SourceInstalled)
                    {
                        GeneralTracer.Info($"Downgrading to backed-up package: {rpmFile}");
                        await _commandRunner.RunOrThrowAsync(
                            "rpm", new[] { "-Uvh", "--oldpackage", rpmFile }, cancellationToken);
                    }
                    else
                    {
                        var packageName = await GetRpmPackageNameAsync(rpmFile, cancellationToken);
                        if (!string.IsNullOrEmpty(packageName))
                        {
                            GeneralTracer.Info($"Removing freshly installed package: {packageName}");
                            await RunQuietAsync("rpm", new[] { "-e", packageName }, cancellationToken);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(rpmFile)}: {ex.Message}");
                }
            }

            // ── .ko backup: restore into /lib/modules + depmod + modprobe, or remove fresh install ──
            var koFiles = backupFiles.Where(f => f.EndsWith(".ko", StringComparison.OrdinalIgnoreCase)).ToList();
            if (koFiles.Count > 0)
            {
                foreach (var koFile in koFiles)
                {
                    var moduleName = Path.GetFileNameWithoutExtension(koFile);
                    try
                    {
                        // Unload the module first; being not loaded is fine.
                        await RunQuietAsync("modprobe", new[] { "-r", moduleName }, cancellationToken);

                        if (source == BackupManifest.SourceInstalled)
                        {
                            Directory.CreateDirectory(updatesDir);
                            var targetPath = Path.Combine(updatesDir, Path.GetFileName(koFile));
                            File.Copy(koFile, targetPath, overwrite: true);
                            GeneralTracer.Info($"Restored module file: {targetPath}");
                        }
                        else
                        {
                            // Fresh install: the backup holds a copy of the incoming module — remove it.
                            var installedPath = !string.IsNullOrEmpty(installState?.ModuleTargetPath)
                                ? installState.ModuleTargetPath
                                : Path.Combine(updatesDir, Path.GetFileName(koFile));
                            if (File.Exists(installedPath))
                            {
                                File.Delete(installedPath);
                                GeneralTracer.Info($"Removed freshly installed module: {installedPath}");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{moduleName}: {ex.Message}");
                    }
                }

                // Rebuild module dependencies and reload the restored modules.
                try
                {
                    await _commandRunner.RunOrThrowAsync("depmod", new[] { "-a" }, cancellationToken);

                    if (source == BackupManifest.SourceInstalled)
                    {
                        foreach (var koFile in koFiles)
                        {
                            var moduleName = Path.GetFileNameWithoutExtension(koFile);
                            await _commandRunner.RunOrThrowAsync("modprobe", new[] { moduleName }, cancellationToken);
                            GeneralTracer.Info($"Reloaded module: {moduleName}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"depmod/modprobe: {ex.Message}");
                }
            }

            if (failures.Count > 0)
            {
                GeneralTracer.Error($"Linux rollback finished with failures: {string.Join("; ", failures)}");
                return false;
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("Linux driver rollback failed", ex);
            return false;
        }
    }

    // ─── Installed driver inventory ────────────────────────────────────

    /// <inheritdoc/>
    public override async Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(
        CancellationToken cancellationToken = default)
    {
        var drivers = new List<InstalledDriverInfo>();

        // Loaded kernel modules first.
        var lsmod = await RunQuietAsync("lsmod", Array.Empty<string>(), cancellationToken);
        if (string.IsNullOrEmpty(lsmod))
            return drivers;

        var moduleNames = lsmod
            .Split('\n')
            .Skip(1) // first line is the header
            .Select(line => line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(columns => columns.Length > 0 && !string.IsNullOrEmpty(columns[0]))
            .Select(columns => columns[0])
            .Distinct()
            .ToList();

        // Enrich with modinfo in parallel (bounded) — hundreds of modules would make a
        // sequential enumeration painfully slow.
        using var gate = new SemaphoreSlim(4);
        var enrichTasks = moduleNames.Select(async moduleName =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var driver = new InstalledDriverInfo
                {
                    Name = moduleName,
                    Version = "unknown",
                    Provider = "kernel"
                };

                var info = await RunQuietAsync("modinfo", new[] { moduleName }, cancellationToken);
                if (!string.IsNullOrEmpty(info))
                {
                    foreach (var infoLine in info.Split('\n'))
                    {
                        var trimmed = infoLine.Trim();
                        if (trimmed.StartsWith("version:", StringComparison.OrdinalIgnoreCase) &&
                            trimmed.Length > 8)
                        {
                            driver.Version = trimmed[8..].Trim();
                        }
                        else if (trimmed.StartsWith("description:", StringComparison.OrdinalIgnoreCase) &&
                                 trimmed.Length > 12)
                        {
                            driver.Provider = trimmed[12..].Trim();
                        }
                    }

                    var modPath = await RunQuietAsync("modinfo", new[] { "-n", moduleName }, cancellationToken);
                    driver.FilePath = modPath.Trim();
                }

                return driver;
            }
            finally
            {
                gate.Release();
            }
        }).ToList();

        var enriched = await Task.WhenAll(enrichTasks);
        drivers.AddRange(enriched);

        return drivers;
    }

    // ─── Driver discovery overrides ────────────────────────────────────

    /// <inheritdoc/>
    protected override string GetDefaultSearchPattern() => "*.ko";

    /// <inheritdoc/>
    public override async Task<List<DriverInfo>> GetDriversFromDirectoryAsync(
        string directoryPath,
        string? searchPattern = null,
        CancellationToken cancellationToken = default)
    {
        var drivers = new List<DriverInfo>();

        try
        {
            GeneralTracer.Info($"Reading Linux drivers from directory: {directoryPath}");

            if (!Directory.Exists(directoryPath))
            {
                GeneralTracer.Warn($"Directory not found: {directoryPath}");
                return drivers;
            }

            // Search for kernel modules, .deb, and .rpm packages
            var driverFiles = new List<string>();
            driverFiles.AddRange(Directory.GetFiles(directoryPath, searchPattern ?? "*.ko",
                SearchOption.AllDirectories));

            if (searchPattern is null)
            {
                driverFiles.AddRange(Directory.GetFiles(directoryPath, "*.deb",
                    SearchOption.AllDirectories));
                driverFiles.AddRange(Directory.GetFiles(directoryPath, "*.rpm",
                    SearchOption.AllDirectories));
            }

            GeneralTracer.Info($"Found {driverFiles.Count} Linux driver file(s)");

            foreach (var filePath in driverFiles)
            {
                if (cancellationToken.IsCancellationRequested)
                    break;

                try
                {
                    var driverInfo = await ParseLinuxDriverFileAsync(filePath, cancellationToken);
                    if (driverInfo is not null)
                        drivers.Add(driverInfo);
                }
                catch (Exception ex)
                {
                    GeneralTracer.Warn($"Failed to parse driver file: {filePath} - {ex.Message}");
                }
            }

            GeneralTracer.Info($"Loaded {drivers.Count} Linux driver(s) from directory");
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"Error reading drivers from directory: {directoryPath}", ex);
        }

        return drivers;
    }

    // ─── Private: Format-specific installers ───────────────────────────

    /// <summary>
    /// Installs a kernel module the standard way: copy into /lib/modules/{release}/updates,
    /// rebuild module dependencies (depmod), then load by name (modprobe). Falls back to a
    /// direct insmod when the standard tree is not writable.
    /// Never falls back to `modprobe &lt;name&gt;` after a failed insmod — that would silently load
    /// an older module of the same name from the standard paths.
    /// </summary>
    private async Task InstallKernelModuleAsync(
        PipelineContext context,
        string modulePath,
        CancellationToken cancellationToken)
    {
        GeneralTracer.Info($"Installing kernel module: {modulePath}");

        string release;
        try
        {
            release = await GetKernelReleaseAsync(cancellationToken);
            var updatesDir = $"/lib/modules/{release}/updates";
            Directory.CreateDirectory(updatesDir);

            var targetPath = Path.Combine(updatesDir, Path.GetFileName(modulePath));
            File.Copy(modulePath, targetPath, overwrite: true);
            GeneralTracer.Info($"Module copied to {targetPath}");

            // Persist for rollback: install_state.json in the backup dir (when one exists).
            var backupDirectory = context.Result.BackupPath;
            if (!string.IsNullOrEmpty(backupDirectory))
            {
                InstallStateStore.TrySave(new InstallState
                {
                    KernelRelease = release,
                    ModuleTargetPath = targetPath,
                    Platform = "Linux"
                }, backupDirectory);
            }

            // Rebuild module dependency tables so modprobe resolves the new module.
            await _commandRunner.RunOrThrowAsync("depmod", new[] { "-a" }, cancellationToken);
            var moduleName = Path.GetFileNameWithoutExtension(modulePath);
            await _commandRunner.RunOrThrowAsync("modprobe", new[] { moduleName }, cancellationToken);
            GeneralTracer.Info($"Module loaded via modprobe: {moduleName}");
            return;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DriverInstallationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The standard /lib/modules flow failed (read-only tree, unusual layout, ...).
            GeneralTracer.Warn($"InstallKernelModuleAsync: standard flow failed ({ex.Message}); falling back to direct insmod.");
        }

        // Fallback: load directly from the given path. On failure there is no safe fallback —
        // surfacing the error avoids silently loading a different module version.
        await _commandRunner.RunOrThrowAsync("insmod", new[] { modulePath }, cancellationToken);
        GeneralTracer.Info("Module loaded via insmod");
    }

    /// <summary>
    /// Installs a DKMS source tree (directory containing dkms.conf): copies it to
    /// /usr/src/{name}-{version}, then dkms add/build/install.
    /// </summary>
    private async Task InstallDriverUsingDkmsAsync(
        PipelineContext context,
        string sourceDirectory,
        CancellationToken cancellationToken)
    {
        GeneralTracer.Info($"Installing driver via DKMS: {sourceDirectory}");

        var (moduleName, moduleVersion) = ParseDkmsConf(Path.Combine(sourceDirectory, "dkms.conf"));

        if (string.IsNullOrEmpty(moduleName) || string.IsNullOrEmpty(moduleVersion))
        {
            throw new DriverInstallationException(
                "dkms.conf is missing PACKAGE_NAME or PACKAGE_VERSION; cannot install via DKMS.");
        }

        var targetDir = $"/usr/src/{moduleName}-{moduleVersion}";
        if (Directory.Exists(targetDir))
        {
            Directory.Delete(targetDir, recursive: true);
        }

        CopyDirectory(sourceDirectory, targetDir);

        await _commandRunner.RunOrThrowAsync("dkms", new[] { "add", "-m", moduleName, "-v", moduleVersion }, cancellationToken);
        await _commandRunner.RunOrThrowAsync("dkms", new[] { "build", "-m", moduleName, "-v", moduleVersion }, cancellationToken);
        await _commandRunner.RunOrThrowAsync("dkms", new[] { "install", "-m", moduleName, "-v", moduleVersion, "--force" }, cancellationToken);

        context.Bag["DkmsModuleName"] = moduleName;
        context.Bag["DkmsModuleVersion"] = moduleVersion;

        // Persist for rollback: install_state.json in the backup dir (when one exists).
        var backupDirectory = context.Result.BackupPath;
        if (!string.IsNullOrEmpty(backupDirectory))
        {
            InstallStateStore.TrySave(new InstallState
            {
                DkmsModule = moduleName,
                DkmsVersion = moduleVersion,
                Platform = "Linux"
            }, backupDirectory);
        }

        GeneralTracer.Info($"DKMS module installed: {moduleName} {moduleVersion}");
    }

    private async Task InstallDebPackageAsync(
        string packagePath,
        CancellationToken cancellationToken)
    {
        GeneralTracer.Info($"Installing Debian package: {packagePath}");

        try
        {
            await _commandRunner.RunOrThrowAsync("dpkg", new[] { "-i", packagePath }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Most common dpkg failure is unsatisfied dependencies; repair them via apt and
            // re-run the install. Keep the original failure for diagnosis when repair also fails.
            GeneralTracer.Warn($"InstallDebPackageAsync: dpkg -i failed ({ex.Message}); attempting apt-get -f install.");

            try
            {
                await _commandRunner.RunOrThrowAsync("apt-get", new[] { "install", "-f", "-y" }, cancellationToken);
                await _commandRunner.RunOrThrowAsync("dpkg", new[] { "-i", packagePath }, cancellationToken);
                GeneralTracer.Info("Debian package installed after dependency repair");
                return;
            }
            catch (Exception repairEx)
            {
                throw new DriverInstallationException(
                    $"dpkg -i failed and dependency repair did not help. " +
                    $"Original error: {ex.Message}; repair error: {repairEx.Message}",
                    innerException: repairEx,
                    canRetry: false);
            }
        }

        GeneralTracer.Info("Debian package installed");
    }

    private async Task InstallRpmPackageAsync(
        string packagePath,
        CancellationToken cancellationToken)
    {
        GeneralTracer.Info($"Installing RPM package: {packagePath}");

        try
        {
            await _commandRunner.RunOrThrowAsync("rpm", new[] { "-ivh", packagePath }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fallback to dnf. Keep the rpm failure reason — if dnf also fails the propagated
            // dnf exception would otherwise mask the original cause.
            GeneralTracer.Warn($"InstallRpmPackageAsync: rpm -ivh failed ({ex.Message}), falling back to dnf.");

            try
            {
                await _commandRunner.RunOrThrowAsync("dnf", new[] { "install", "-y", packagePath }, cancellationToken);
            }
            catch (Exception dnfEx)
            {
                throw new DriverInstallationException(
                    $"rpm -ivh failed and dnf fallback failed. " +
                    $"Original error: {ex.Message}; dnf error: {dnfEx.Message}",
                    innerException: dnfEx,
                    canRetry: false);
            }
        }

        GeneralTracer.Info("RPM package installed");
    }

    // ─── Private: Helpers ──────────────────────────────────────────────

    private async Task<string> GetKernelReleaseAsync(CancellationToken cancellationToken)
    {
        var result = await _commandRunner.RunOrThrowAsync("uname", new[] { "-r" }, cancellationToken);
        return result.StandardOutput.Trim();
    }

    /// <summary>
    /// Runs a command ignoring failures; returns stdout on success, empty string otherwise.
    /// </summary>
    private async Task<string> RunQuietAsync(
        string command,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _commandRunner.RunAsync(command, arguments, cancellationToken);
            return result.Success ? result.StandardOutput : string.Empty;
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"RunQuietAsync: {command} failed: {ex.Message}");
            return string.Empty;
        }
    }

    private async Task<string> GetDebPackageNameAsync(string debPath, CancellationToken cancellationToken)
    {
        var output = await RunQuietAsync("dpkg-deb", new[] { "-f", debPath, "Package" }, cancellationToken);
        return output.Trim();
    }

    private async Task<string> GetRpmPackageNameAsync(string rpmPath, CancellationToken cancellationToken)
    {
        var output = await RunQuietAsync("rpm", new[] { "-q", "--qf", "%{NAME}", "-p", rpmPath }, cancellationToken);
        return output.Trim();
    }

    /// <summary>
    /// Parses PACKAGE_NAME / PACKAGE_VERSION from a dkms.conf file (shell-style assignments).
    /// </summary>
    private static (string Name, string Version) ParseDkmsConf(string dkmsConfPath)
    {
        string? name = null;
        string? version = null;

        try
        {
            foreach (var rawLine in File.ReadAllLines(dkmsConfPath))
            {
                var line = rawLine.Trim();
                if (line.StartsWith('#') || !line.Contains('='))
                    continue;

                var eq = line.IndexOf('=');
                var key = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim().Trim('"', '\'');

                if (key.Equals("PACKAGE_NAME", StringComparison.OrdinalIgnoreCase))
                    name = value;
                else if (key.Equals("PACKAGE_VERSION", StringComparison.OrdinalIgnoreCase))
                    version = value;
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"ParseDkmsConf failed for '{dkmsConfPath}': {ex.Message}");
        }

        return (name ?? string.Empty, version ?? string.Empty);
    }

    private static void CopyDirectory(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);

        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(dir, Path.Combine(targetDir, Path.GetFileName(dir)));
        }
    }

    // ─── Private: File parsing ─────────────────────────────────────────

    private async Task<DriverInfo?> ParseLinuxDriverFileAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var driverInfo = new DriverInfo
            {
                Name = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath,
                TargetOS = "Linux",
                Architecture = Environment.Is64BitOperatingSystem ? "x64" : "x86"
            };

            var extension = Path.GetExtension(filePath).ToLowerInvariant();

            switch (extension)
            {
                case ".ko":
                    await ParseKernelModuleAsync(filePath, driverInfo, cancellationToken);
                    break;
                case ".deb":
                    await ParseDebPackageAsync(filePath, driverInfo, cancellationToken);
                    break;
                case ".rpm":
                    await ParseRpmPackageAsync(filePath, driverInfo, cancellationToken);
                    break;
            }

            // Record the computed hash as diagnostics only — never as an integrity expectation
            // (self-computed hashes validate nothing).
            driverInfo.Metadata["ComputedSHA256"] = await HashValidator.ComputeHashAsync(
                filePath, "SHA256", cancellationToken);

            return driverInfo;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"Failed to parse driver file: {filePath} - {ex.Message}");
            return null;
        }
    }

    private async Task ParseKernelModuleAsync(
        string koPath,
        DriverInfo driverInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _commandRunner.RunAsync("modinfo", new[] { koPath }, cancellationToken);
            var output = result.Success ? result.StandardOutput : string.Empty;
            var lines = output.Split('\n');

            foreach (var line in lines)
            {
                var trimmed = line.Trim();

                if (trimmed.StartsWith("version:", StringComparison.OrdinalIgnoreCase))
                    driverInfo.Version = trimmed[8..].Trim();
                else if (trimmed.StartsWith("description:", StringComparison.OrdinalIgnoreCase))
                    driverInfo.Description = trimmed[12..].Trim();
                else if (trimmed.StartsWith("alias:", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(driverInfo.HardwareId))
                        driverInfo.HardwareId = trimmed[6..].Trim();
                }
            }

            if (string.IsNullOrEmpty(driverInfo.Version))
                driverInfo.Version = "1.0.0";
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"Could not get module info for {koPath}: {ex.Message}");
            driverInfo.Version = "1.0.0";
        }
    }

    private async Task ParseDebPackageAsync(
        string debPath,
        DriverInfo driverInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            // No shell escaping needed — ArgumentList bypasses the shell entirely
            var result = await _commandRunner.RunAsync("dpkg-deb", new[] { "-I", debPath }, cancellationToken);
            var output = result.Success ? result.StandardOutput : string.Empty;

            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();

                if (trimmed.StartsWith("Version:", StringComparison.OrdinalIgnoreCase))
                    driverInfo.Version = trimmed[8..].Trim();
                else if (trimmed.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
                    driverInfo.Description = trimmed[12..].Trim();
            }

            if (string.IsNullOrEmpty(driverInfo.Version))
                driverInfo.Version = "1.0.0";
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"Could not get package info for {debPath}: {ex.Message}");
            driverInfo.Version = "1.0.0";
        }
    }

    private async Task ParseRpmPackageAsync(
        string rpmPath,
        DriverInfo driverInfo,
        CancellationToken cancellationToken)
    {
        try
        {
            // No shell escaping needed — ArgumentList bypasses the shell entirely
            var result = await _commandRunner.RunAsync("rpm", new[] { "-qip", rpmPath }, cancellationToken);
            var output = result.Success ? result.StandardOutput : string.Empty;

            foreach (var line in output.Split('\n'))
            {
                var trimmed = line.Trim();

                if (trimmed.StartsWith("Version", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = trimmed.Split(':');
                    if (parts.Length > 1)
                        driverInfo.Version = parts[1].Trim();
                }
                else if (trimmed.StartsWith("Summary", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = trimmed.Split(':');
                    if (parts.Length > 1)
                        driverInfo.Description = parts[1].Trim();
                }
            }

            if (string.IsNullOrEmpty(driverInfo.Version))
                driverInfo.Version = "1.0.0";
        }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"Could not get package info for {rpmPath}: {ex.Message}");
            driverInfo.Version = "1.0.0";
        }
    }
}
