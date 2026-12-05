using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace DrivelutionTest.Smoke;

/// <summary>
/// Real-machine smoke tests. They exercise only NON-DESTRUCTIVE flows against the actual
/// operating system: pnputil enumeration (read-only), INF directory scanning (temp files),
/// and a DryRun pipeline (no install, no backup, no system change).
/// Real driver INSTALL/ROLLBACK flows are intentionally NOT covered here — those require an
/// elevated test machine with disposable snapshots; run them manually per the release checklist.
/// </summary>
public class RealMachineSmokeTests
{
    [Fact]
    public async Task Smoke_GetInstalledDrivers_RealPnputil()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var updater = GeneralDrivelution.Create(new DrivelutionOptions());
        var drivers = await updater.GetInstalledDriversAsync();

        // This machine has driver-store packages; the parser must produce usable entries.
        Assert.NotEmpty(drivers);
        Assert.All(drivers, d => Assert.False(string.IsNullOrEmpty(d.PublishedName)));
        Assert.Contains(drivers, d => d.PublishedName.StartsWith("oem", StringComparison.OrdinalIgnoreCase));
        // Version extraction works on the real Win11 combined "<date> <version>" field.
        Assert.Contains(drivers, d => !string.IsNullOrEmpty(d.Version) &&
            d.Version.Split('.').All(p => p.Length > 0 && p.All(char.IsAsciiDigit)));
    }

    [Fact]
    public async Task Smoke_GetDriversFromDirectory_ParsesMockInf()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"drivelution_smoke_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var inf = Path.Combine(dir, "smoke_driver.inf");
            await File.WriteAllTextAsync(inf, """
                [Version]
                Signature="$Windows NT$"
                Class=Sample
                DriverVer=01/15/2024,1.2.3.4

                [Strings]
                Vendor.Desc="Smoke Test Driver"

                [Sample.Install]
                DriverDesc=%Vendor.Desc%
                HardwareId=ROOT\SMOKE\0001
                """);

            var updater = GeneralDrivelution.Create(new DrivelutionOptions());
            var drivers = await updater.GetDriversFromDirectoryAsync(dir, "*.inf");

            var driver = Assert.Single(drivers);
            Assert.Equal("smoke_driver", driver.Name);
            Assert.Equal("1.2.3.4", driver.Version);
            Assert.Equal(new DateTime(2024, 1, 15), driver.ReleaseDate.Date);
            // [Strings] indirection is resolved for DriverDesc.
            Assert.Equal("Smoke Test Driver", driver.Description);
            Assert.Equal("ROOT\\SMOKE\\0001", driver.HardwareId);
            // The file's own hash must NOT be presented as an integrity expectation.
            Assert.True(string.IsNullOrEmpty(driver.Hash));
            Assert.False(string.IsNullOrEmpty(driver.Metadata["ComputedSHA256"]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Smoke_DryRunPipeline_RealMachine_NoSystemChanges()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"drivelution_smoke_{Guid.NewGuid():N}");
        var backupRoot = Path.Combine(Path.GetTempPath(), $"drivelution_smoke_bk_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(backupRoot);
        try
        {
            var inf = Path.Combine(dir, "smoke_dryrun.inf");
            await File.WriteAllTextAsync(inf, """
                [Version]
                Signature="$Windows NT$"
                Class=Sample
                DriverVer=01/15/2024,1.2.3.4

                [Sample.Install]
                DriverDesc="Smoke DryRun Driver"
                """);

            var options = new DrivelutionOptions
            {
                DefaultBackupPath = backupRoot,
                // Test runners are not elevated: warn and continue so the pipeline reaches DryRun
                // completion instead of stopping at the permission gate.
                ForceTerminateOnPermissionFailure = false
            };
            var updater = GeneralDrivelution.Create(options);

            var driver = new DriverInfo
            {
                Name = "smoke_dryrun",
                Version = "1.2.3.4",
                FilePath = inf,
                TargetOS = "Windows",
                Architecture = Environment.Is64BitOperatingSystem ? "x64" : "x86"
            };
            var strategy = new UpdateStrategy { DryRun = true, RequireBackup = true };

            var result = await updater.UpdateAsync(driver, strategy);

            Assert.True(result.Success, string.Join(Environment.NewLine, result.StepLogs));
            Assert.Equal(UpdateStatus.DryRunCompleted, result.Status);
            Assert.True(result.IsDryRun);
            // No backup was taken and nothing was installed.
            Assert.Null(result.BackupPath);
            Assert.False(Directory.EnumerateDirectories(backupRoot).Any());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
            if (Directory.Exists(backupRoot))
                Directory.Delete(backupRoot, recursive: true);
        }
    }

    [Fact]
    public void Smoke_GetPlatformInfo_ReportsCurrentMachine()
    {
        var info = GeneralDrivelution.GetPlatformInfo();

        var expected = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : info.Platform;
        Assert.Equal(expected, info.Platform);
        Assert.Equal(expected == "Windows" || expected == "Linux", info.IsSupported);
        Assert.False(string.IsNullOrEmpty(info.Architecture));
    }
}
