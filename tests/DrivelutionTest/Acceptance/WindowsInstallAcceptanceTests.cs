using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Utilities;
using GeneralUpdate.Drivelution.Windows.Implementation;
using System.Diagnostics;

namespace DrivelutionTest.Acceptance;

/// <summary>
/// REAL driver-store acceptance tests for disposable VMs: they perform actual installs and
/// rollbacks via pnputil, so they run only when <see cref="AcceptanceGate"/> is armed — see the
/// conditions there and the preconditions in scripts/acceptance/run-windows-acceptance.ps1.
/// Install/rollback runs against a caller-provided test driver package passed via
/// DRIVELUTION_ACCEPTANCE_INF (an INF inside a package directory; use a test-signed or
/// otherwise approved package). Otherwise the tests are reported as skipped, with the reason:
/// normal CI stays green without ever passing a gate that was not exercised.
/// </summary>
public class WindowsInstallAcceptanceTests
{
    private static string InfPath => AcceptanceGate.InfPath;

    private static readonly List<string> TempRoots = new();

    [WindowsAcceptanceFact]
    public async Task Acceptance_Install_ThenRollback_RoundTrip()
    {
        var originalName = Path.GetFileName(InfPath);
        var updater = CreateUpdater();
        await CleanupLeftoversAsync(originalName);

        try
        {
            var driver = BuildDriver();
            var strategy = new UpdateStrategy
            {
                RequireBackup = true,
                BackupPath = NewTempRoot(),
                FailOnVerificationFailure = false
            };

            // ── Fresh install ──
            var install = await updater.UpdateAsync(driver, strategy);
            Assert.True(install.Success, string.Join(Environment.NewLine, install.StepLogs));
            Assert.Contains(
                install.StepLogs,
                l => l.Contains("completed", StringComparison.OrdinalIgnoreCase) || l.Contains("restart", StringComparison.OrdinalIgnoreCase));

            var installedAfterInstall = await updater.GetInstalledDriversAsync();
            Assert.Contains(installedAfterInstall,
                d => d.Name.Equals(Path.GetFileNameWithoutExtension(originalName), StringComparison.OrdinalIgnoreCase));

            // Install state must have been persisted for precise rollback.
            Assert.NotNull(install.BackupPath);
            var state = InstallStateStore.Load(install.BackupPath!);
            Assert.NotNull(state);
            Assert.False(string.IsNullOrEmpty(state!.PublishedName));

            // ── Rollback (fresh install: removes the newly added package) ──
            var rollback = await updater.RollbackAsync(install.BackupPath!);
            Assert.True(rollback);

            var installedAfterRollback = await updater.GetInstalledDriversAsync();
            Assert.DoesNotContain(installedAfterRollback,
                d => d.PublishedName.Equals(state.PublishedName, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await CleanupLeftoversAsync(originalName);
            CleanupTempRoots();
        }
    }

    [WindowsAcceptanceFact]
    public async Task Acceptance_InstalledBackupHook_ExportsStorePackage()
    {
        var originalName = Path.GetFileName(InfPath);
        await CleanupLeftoversAsync(originalName);

        try
        {
            var updater = CreateUpdater();

            // Install first so a matching package exists in the driver store.
            var strategy = new UpdateStrategy { RequireBackup = true, BackupPath = NewTempRoot() };
            var install = await updater.UpdateAsync(BuildDriver(), strategy);
            Assert.True(install.Success, string.Join(Environment.NewLine, install.StepLogs));

            // A second install now finds the installed package; the backup hook must export it
            // from the driver store (full package with catalog) instead of copying local files.
            var strategy2 = new UpdateStrategy { RequireBackup = true, BackupPath = NewTempRoot() };
            var update = await updater.UpdateAsync(BuildDriver(), strategy2);
            Assert.True(update.Success, string.Join(Environment.NewLine, update.StepLogs));
            Assert.NotNull(update.BackupPath);

            var manifest = BackupManifestStore.Load(update.BackupPath!);
            Assert.NotNull(manifest);
            Assert.Equal(BackupManifest.SourceInstalled, manifest!.Source);
            Assert.NotEmpty(manifest.Files);
        }
        finally
        {
            await CleanupLeftoversAsync(originalName);
            CleanupTempRoots();
        }
    }

    // ─── Helpers ───────────────────────────────────────────────────────

    private static WindowsGeneralDrivelution CreateUpdater()
    {
        var options = new DrivelutionOptions
        {
            DefaultBackupPath = NewTempRoot(),
            DefaultTimeoutSeconds = 120
        };
        return new WindowsGeneralDrivelution(
            new WindowsDriverValidator(),
            new WindowsDriverBackup(),
            new CommandRunner(),
            options);
    }

    private static DriverInfo BuildDriver()
    {
        return new DriverInfo
        {
            Name = Path.GetFileNameWithoutExtension(InfPath),
            Version = "1.0.0",
            FilePath = InfPath,
            TargetOS = "Windows",
            Architecture = Environment.Is64BitOperatingSystem ? "x64" : "x86"
        };
    }

    private static async Task CleanupLeftoversAsync(string originalName)
    {
        try
        {
            var updater = CreateUpdater();
            var installed = await updater.GetInstalledDriversAsync();
            var leftovers = installed
                .Where(d => d.Name.Equals(Path.GetFileNameWithoutExtension(originalName), StringComparison.OrdinalIgnoreCase))
                .Select(d => d.PublishedName)
                .ToList();

            foreach (var published in leftovers)
            {
                await DeleteDriverPackageAsync(published);
            }
        }
        catch
        {
            // Cleanup is best-effort.
        }
    }

    private static async Task DeleteDriverPackageAsync(string publishedName)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pnputil.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/delete-driver");
        psi.ArgumentList.Add(publishedName);
        psi.ArgumentList.Add("/force");

        using var process = Process.Start(psi);
        if (process is not null)
            await process.WaitForExitAsync();
    }

    private static string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"drivelution_accept_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        lock (TempRoots)
        {
            TempRoots.Add(root);
        }
        return root;
    }

    private static void CleanupTempRoots()
    {
        lock (TempRoots)
        {
            foreach (var root in TempRoots)
            {
                try
                {
                    if (Directory.Exists(root))
                        Directory.Delete(root, recursive: true);
                }
                catch
                {
                    // best-effort
                }
            }

            TempRoots.Clear();
        }
    }
}
