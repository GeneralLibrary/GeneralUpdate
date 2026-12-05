using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Network;
using GeneralUpdate.Drivelution.Core.Pipeline;
using GeneralUpdate.Drivelution.Core.Utilities;
using GeneralUpdate.Drivelution.Linux.Helpers;
using Moq;

namespace DrivelutionTest.Features;

/// <summary>
/// Tests for the new pipeline capabilities: cancel/timeout distinction, dry-run,
/// real rollback, incremental skip, batch concurrency/priority, backup manifests,
/// restart orchestration, and the HTTP downloader's request validation.
/// </summary>
public class NewFeaturesTests
{
    private readonly Mock<IDriverValidator> _validatorMock;
    private readonly Mock<IDriverBackup> _backupMock;
    private readonly DrivelutionOptions _options;

    public NewFeaturesTests()
    {
        _validatorMock = new Mock<IDriverValidator>();
        _backupMock = new Mock<IDriverBackup>();
        _options = new DrivelutionOptions { DefaultTimeoutSeconds = 10 };

        _validatorMock.Setup(v => v.ValidateIntegrityAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _validatorMock.Setup(v => v.ValidateSignatureAsync(
                It.IsAny<string>(), It.IsAny<IEnumerable<string>>(), It.IsAny<IEnumerable<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _validatorMock.Setup(v => v.ValidateCompatibilityAsync(It.IsAny<DriverInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _backupMock.Setup(b => b.BackupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
    }

    private static DriverInfo CreateDriver(string name = "test", string? version = "1.0.0")
    {
        var path = Path.Combine(Path.GetTempPath(), $"drivelution_{Guid.NewGuid():N}", $"{name}.sys");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "test content");
        return new DriverInfo { Name = name, Version = version ?? string.Empty, FilePath = path };
    }

    #region Cancel vs timeout

    [Fact]
    public async Task UpdateAsync_UserCancellation_ReportsCancelledNotTimeout()
    {
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            async ct => await Task.Delay(Timeout.Infinite, ct));
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy { RequireBackup = false, TimeoutSeconds = 30 };
        using var cts = new CancellationTokenSource(200);

        var result = await updater.UpdateAsync(driver.Driver, strategy, cancellationToken: cts.Token);

        Assert.False(result.Success);
        Assert.Equal(UpdateStatus.Cancelled, result.Status);
        Assert.Equal(ErrorType.UserCancelled, result.Error?.Type);
        Assert.Equal("ERR_CANCELLED", result.Error?.Code);
    }

    [Fact]
    public async Task UpdateAsync_Timeout_ReportsTimeoutWithRetryHint()
    {
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            async ct => await Task.Delay(Timeout.Infinite, ct));
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy { RequireBackup = false, TimeoutSeconds = 1 };

        var result = await updater.UpdateAsync(driver.Driver, strategy);

        Assert.False(result.Success);
        Assert.Equal(ErrorType.Timeout, result.Error?.Type);
        Assert.Equal("ERR_TIMEOUT", result.Error?.Code);
        Assert.Contains("TimeoutSeconds", result.Error?.SuggestedResolution);
    }

    [Fact]
    public async Task UpdateAsync_ForceUpdate_IgnoresUserCancellationDuringRun()
    {
        // Install ignores its token and finishes quickly; the user cancels meanwhile.
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            ct => Task.Delay(300, CancellationToken.None));
        using var driver = new TempDriver(CreateDriver());
        using var cts = new CancellationTokenSource(50);
        var strategy = new UpdateStrategy
        {
            RequireBackup = false,
            ForceUpdate = true,
            TimeoutSeconds = 30
        };

        var result = await updater.UpdateAsync(driver.Driver, strategy, cancellationToken: cts.Token);

        // Cancellation must not preempt a forced update; timeout still applies.
        Assert.True(result.Success);
        Assert.Equal(UpdateStatus.Succeeded, result.Status);
    }

    [Fact]
    public async Task UpdateAsync_ForceUpdate_PreCancelledBeforeStart_ReportsCancelled()
    {
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options, _ => Task.CompletedTask);
        using var driver = new TempDriver(CreateDriver());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var strategy = new UpdateStrategy { RequireBackup = false, ForceUpdate = true };

        var result = await updater.UpdateAsync(driver.Driver, strategy, cancellationToken: cts.Token);

        Assert.False(result.Success);
        Assert.Equal(UpdateStatus.Cancelled, result.Status);
    }

    #endregion

    #region Dry run

    [Fact]
    public async Task UpdateAsync_DryRun_ChecksOnly_NoInstallNoBackup()
    {
        var installCount = 0;
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            _ => { Interlocked.Increment(ref installCount); return Task.CompletedTask; });
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy { RequireBackup = true, DryRun = true, BackupPath = Path.GetTempPath() };

        var result = await updater.UpdateAsync(driver.Driver, strategy);

        Assert.True(result.Success);
        Assert.Equal(UpdateStatus.DryRunCompleted, result.Status);
        Assert.True(result.IsDryRun);
        Assert.Equal(0, installCount);
        _backupMock.Verify(b => b.BackupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(result.BackupPath);
    }

    #endregion

    #region Incremental / version check

    [Fact]
    public async Task UpdateAsync_IncrementalMode_InstalledEqualOrNewer_Skips()
    {
        var installCount = 0;
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            _ => { Interlocked.Increment(ref installCount); return Task.CompletedTask; },
            installed => new List<InstalledDriverInfo> { new() { Name = "test", Version = "2.0.0" } });
        using var driver = new TempDriver(CreateDriver(version: "1.0.0"));
        var strategy = new UpdateStrategy { RequireBackup = false, Mode = UpdateMode.Incremental };

        var result = await updater.UpdateAsync(driver.Driver, strategy);

        Assert.True(result.Success);
        Assert.Equal(UpdateStatus.Skipped, result.Status);
        Assert.Equal("2.0.0", result.PreviousVersion);
        Assert.Equal(0, installCount);
    }

    [Fact]
    public async Task UpdateIfNeededAsync_NewerVersion_ProceedsToUpdate()
    {
        var installCount = 0;
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            _ => { Interlocked.Increment(ref installCount); return Task.CompletedTask; },
            installed => new List<InstalledDriverInfo> { new() { Name = "test", Version = "1.0.0" } });
        using var driver = new TempDriver(CreateDriver(version: "2.0.0"));

        var result = await updater.UpdateIfNeededAsync(driver.Driver);

        Assert.True(result.Success);
        Assert.NotEqual(UpdateStatus.Skipped, result.Status);
        Assert.Equal(1, installCount);
        Assert.Equal("1.0.0", result.PreviousVersion);
    }

    #endregion

    #region Real rollback

    [Fact]
    public async Task UpdateAsync_VerificationFails_StrictMode_PerformsRealRollback()
    {
        // The backup mock writes a marker file into the backup dir; the generic manifest-driven
        // rollback must copy it back next to the original driver file.
        _backupMock.Setup(b => b.BackupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string source, string backupPath, CancellationToken ct) =>
            {
                Directory.CreateDirectory(backupPath);
                File.WriteAllText(Path.Combine(backupPath, "rollback_marker.inf"), "previous package");
                return true;
            });

        var verifier = new RollbackTestUpdater(_validatorMock.Object, _backupMock.Object, _options);
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy
        {
            RequireBackup = true,
            BackupPath = Path.Combine(Path.GetTempPath(), $"drivelution_rollback_{Guid.NewGuid():N}"),
            FailOnVerificationFailure = true
        };

        try
        {
            var result = await verifier.UpdateAsync(driver.Driver, strategy);

            Assert.False(result.Success);
            Assert.Equal(UpdateStatus.RolledBack, result.Status);
            Assert.True(result.RolledBack);

            // The backed-up marker must have been restored to the original driver directory —
            // proving the pipeline invoked the real restore, not just a directory check.
            var restoredMarker = Path.Combine(Path.GetDirectoryName(driver.Driver.FilePath)!, "rollback_marker.inf");
            Assert.True(File.Exists(restoredMarker));
        }
        finally
        {
            if (Directory.Exists(strategy.BackupPath))
                Directory.Delete(strategy.BackupPath, recursive: true);
        }
    }

    #endregion

    #region Batch concurrency & priority

    [Fact]
    public async Task BatchUpdateAsync_Priority_SortsHigherPriorityFirst()
    {
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options, _ => Task.CompletedTask);

        var low = CreateDriver("low");
        low.Metadata["Priority"] = "0";
        var high = CreateDriver("high");
        high.Metadata["Priority"] = "10";
        var mid = CreateDriver("mid");
        mid.Metadata["Priority"] = "5";

        var strategy = new UpdateStrategy { RequireBackup = false };
        var result = await updater.BatchUpdateAsync(new[] { low, mid, high }, strategy, BatchMode.Sequential);

        var order = result.Results.Select(r => r.DriverInfo.Name).ToList();
        Assert.Equal(new[] { "high", "mid", "low" }, order);
    }

    [Fact]
    public async Task BatchUpdateAsync_Parallel_RespectsMaxDegreeOfParallelism()
    {
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options,
            _ => Task.Delay(100, CancellationToken.None));

        var drivers = Enumerable.Range(0, 6).Select(_ => CreateDriver($"drv_{Guid.NewGuid():N}")).ToList();
        var strategy = new UpdateStrategy
        {
            RequireBackup = false,
            MaxDegreeOfParallelism = 2
        };

        int current = 0, max = 0;
        updater.OnStepStarted += _ =>
        {
            var now = Interlocked.Increment(ref current);
            int seen;
            do
            {
                seen = Volatile.Read(ref max);
                if (now <= seen) break;
            }
            while (Interlocked.CompareExchange(ref max, now, seen) != seen);

            Thread.Sleep(50); // hold the slot so overlap is observable
            Interlocked.Decrement(ref current);
        };

        try
        {
            var result = await updater.BatchUpdateAsync(drivers, strategy, BatchMode.Parallel);
            Assert.True(result.AllSucceeded);
            Assert.True(max <= 2, $"Observed concurrency {max} exceeded MaxDegreeOfParallelism 2");
        }
        finally
        {
            foreach (var d in drivers)
                TempDriver.Cleanup(d.FilePath);
        }
    }

    #endregion

    #region Backup manifest store

    [Fact]
    public void BackupManifestStore_SaveLoadListPurge_RoundTrip()
    {
        var root = Path.Combine(Path.GetTempPath(), $"drivelution_manifest_{Guid.NewGuid():N}");
        try
        {
            var dir1 = Path.Combine(root, "backup_a");
            var dir2 = Path.Combine(root, "backup_b");
            var dir3 = Path.Combine(root, "not_a_backup"); // no manifest — must never be purged

            Directory.CreateDirectory(dir1);
            Directory.CreateDirectory(dir2);
            Directory.CreateDirectory(dir3);
            File.WriteAllText(Path.Combine(dir3, "keep.txt"), "keep");

            BackupManifestStore.Save(new BackupManifest
            {
                DriverName = "a",
                DriverVersion = "1.0.0",
                OriginalFilePath = @"C:\drivers\a.sys",
                Platform = "Windows",
                Files = new List<BackupFileEntry> { new() { RelativePath = "a.sys", Sha256 = "ab", Size = 2 } }
            }, dir1);
            BackupManifestStore.Save(new BackupManifest
            {
                DriverName = "b",
                DriverVersion = "2.0.0",
                OriginalFilePath = @"C:\drivers\b.sys",
                Platform = "Windows"
            }, dir2);

            var loaded = BackupManifestStore.Load(dir1);
            Assert.NotNull(loaded);
            Assert.Equal("a", loaded!.DriverName);
            Assert.Single(loaded.Files);
            Assert.Equal(dir1, loaded.BackupDirectory);

            var list = BackupManifestStore.List(root);
            Assert.Equal(2, list.Count);
            Assert.Equal("b", list[0].DriverName); // newest first

            var deleted = BackupManifestStore.Purge(root, keep: 1);
            Assert.Equal(1, deleted);
            Assert.True(Directory.Exists(dir3), "directories without a manifest must never be purged");
            Assert.True(Directory.Exists(dir2), "the newest backup (b) must be kept");
            Assert.False(Directory.Exists(dir1), "the oldest backup (a) must be purged");
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ListAndPurgeBackups_FallBackToConfiguredDefaultRoot()
    {
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object,
            new DrivelutionOptions { DefaultBackupPath = Path.Combine(Path.GetTempPath(), $"drivelution_root_{Guid.NewGuid():N}") },
            _ => Task.CompletedTask);

        var backups = await updater.ListBackupsAsync();
        Assert.NotNull(backups);

        var purged = await updater.PurgeBackupsAsync(keep: 3);
        Assert.Equal(0, purged);
    }

    #endregion

    #region Restart orchestration

    [Fact]
    public async Task UpdateAsync_RestartModeImmediate_WithCallback_RestartsAndReports()
    {
        var restarts = 0;
        var options = new DrivelutionOptions
        {
            DefaultTimeoutSeconds = 10,
            RestartCallback = (_, _) => { Interlocked.Increment(ref restarts); return Task.FromResult(true); }
        };
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, options, _ => Task.CompletedTask);
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy { RequireBackup = false, RestartMode = RestartMode.Immediate };

        var result = await updater.UpdateAsync(driver.Driver, strategy);

        Assert.True(result.Success);
        Assert.True(result.RestartRequired);
        Assert.Equal(1, restarts);
    }

    [Fact]
    public async Task UpdateAsync_RestartModePrompt_UserDeclines_RecordsRestartRequired()
    {
        var options = new DrivelutionOptions
        {
            DefaultTimeoutSeconds = 10,
            RestartPromptCallback = _ => Task.FromResult(false)
        };
        var updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, options, _ => Task.CompletedTask);
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy { RequireBackup = false, RestartMode = RestartMode.Prompt };

        var result = await updater.UpdateAsync(driver.Driver, strategy);

        Assert.True(result.Success);
        Assert.Equal(UpdateStatus.RestartRequired, result.Status);
        Assert.True(result.RestartRequired);
    }

    #endregion

    #region Events on the interface

    [Fact]
    public async Task IGeneralDrivelution_ExposesEvents()
    {
        IGeneralDrivelution updater = new TestUpdater(_validatorMock.Object, _backupMock.Object, _options, _ => Task.CompletedTask);
        using var driver = new TempDriver(CreateDriver());
        var strategy = new UpdateStrategy { RequireBackup = false };

        var completed = new List<UpdateResult>();
        updater.OnUpdateCompleted += r => completed.Add(r);

        await updater.UpdateAsync(driver.Driver, strategy);

        Assert.Single(completed);
        Assert.True(completed[0].Success);
    }

    #endregion

    #region Downloader request validation

    [Fact]
    public async Task HttpNetworkDownloader_RejectsInvalidUrls()
    {
        var downloader = new HttpNetworkDownloader();
        var target = Path.Combine(Path.GetTempPath(), $"drivelution_dl_{Guid.NewGuid():N}");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAsync(new NetworkDownloadRequest { Url = "file:///C:/x", TargetDirectory = target }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAsync(new NetworkDownloadRequest { Url = "http://127.0.0.1/x", TargetDirectory = target }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAsync(new NetworkDownloadRequest { Url = "", TargetDirectory = target }));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            downloader.DownloadAsync(new NetworkDownloadRequest { Url = "https://example.com/x", TargetDirectory = "" }));
    }

    #endregion

    #region Helper APIs

#pragma warning disable CA1416 // IsFingerprint/ExtractFingerprints are pure string helpers
    [Fact]
    public void LinuxSignatureHelper_FingerprintDetection()
    {
        Assert.True(LinuxSignatureHelper.IsFingerprint("ABCDEF0123456789ABCDEF0123456789ABCDEF01")); // 40 hex
        Assert.True(LinuxSignatureHelper.IsFingerprint("ABCDEF0123456789"));                          // 16 hex
        Assert.False(LinuxSignatureHelper.IsFingerprint("not-a-fingerprint"));
        Assert.False(LinuxSignatureHelper.IsFingerprint("user@example.com"));
        Assert.False(LinuxSignatureHelper.IsFingerprint("12345"));                                    // too short
    }

    [Fact]
    public void LinuxSignatureHelper_ExtractsFingerprintsFromColonOutput()
    {
        const string output = """
            pub:-:4096:1:ABCDEF0123456789:1600000000:::-:::scESC:
            fpr:::::::::ABCDEF0123456789ABCDEF0123456789ABCDEF01:
            grp:::::::::0123456789ABCDEF0123456789ABCDEF012345678:
            uid:-::::1600000000::USER <user@example.com>::
            fpr:::::::::1111111111111111111111111111111111111112:
            """;

        var fingerprints = LinuxSignatureHelper.ExtractFingerprints(output);

        Assert.Equal(2, fingerprints.Count);
        Assert.Contains("ABCDEF0123456789ABCDEF0123456789ABCDEF01", fingerprints);
        Assert.Contains("1111111111111111111111111111111111111112", fingerprints);
    }
#pragma warning restore CA1416

    [Fact]
    public void CommandExecutionException_CarriesContextAndDefaultsToRetryable()
    {
        var ex = new CommandExecutionException("modprobe", 22, "stdout", "some error");

        Assert.Equal("modprobe", ex.Command);
        Assert.Equal(22, ex.ExitCode);
        Assert.True(ex.CanRetry);
        Assert.Contains("exit code 22", ex.Message);
    }

    [Fact]
    public void RetryPolicy_IsTransient_ClassifiesFailures()
    {
        Assert.True(RetryPolicy.IsTransient(new CommandExecutionException("cmd", 1, "", "")));
        Assert.True(RetryPolicy.IsTransient(new DriverInstallationException("install failed", canRetry: true)));
        Assert.False(RetryPolicy.IsTransient(new DriverInstallationException("install failed", canRetry: false)));
        Assert.False(RetryPolicy.IsTransient(new DriverValidationException("bad", "Integrity")));
        Assert.True(RetryPolicy.IsTransient(new IOException("locked")));
        Assert.False(RetryPolicy.IsTransient(new ArgumentException("bad arg")));

        // A backup failure is retryable by default, and a backup implementation can rule that out.
        Assert.True(RetryPolicy.IsTransient(new DriverBackupException("copy failed")));
        Assert.False(RetryPolicy.IsTransient(new DriverBackupException("backup location misconfigured") { CanRetry = false }));
    }

    #endregion

    #region pnputil parsing (Windows only)

    [Fact]
    public void PnpUtilHelper_ParsesEnumDriversOutput()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string enOutput = """

            Published Name:     oem12.inf
            Original Name:      nvlt.inf
            Provider Name:      NVIDIA
            Class Name:         Display adapters
            Class GUID:         {4d36e968-e325-11ce-bfc1-08002be10318}
            Driver Version:     31.0.15.3623
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher
            File Path:          C:\Windows\INF\nvlt.inf
            Date:               9/22/2023


            Published Name:     oem7.inf
            Original Name:      e1d.inf
            Provider Name:      Intel
            Class Name:         Net
            Driver Version:     12.15.31.4
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher
            File Path:          C:\Windows\INF\e1d.inf
            Date:               2/14/2022

            """;

        var drivers = GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.ParseEnumDrivers(enOutput);

        Assert.Equal(2, drivers.Count);
        Assert.Equal("oem12.inf", drivers[0].PublishedName);
        Assert.Equal("nvlt", drivers[0].Name);
        Assert.Equal("NVIDIA", drivers[0].Provider);
        Assert.Equal("31.0.15.3623", drivers[0].Version);
        Assert.NotNull(drivers[0].Date);
    }

    [Fact]
    public void PnpUtilHelper_ParsesWin11CombinedVersionFormat()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Verbatim sample captured from `pnputil /enum-drivers` on Windows 11 (build 22631):
        // "Driver Version" carries "<date> <version>" and there are no separate Date/File Path lines.
        const string win11Output = """

            Published Name:     oem92.inf
            Original Name:      alexahpconfigrtk2.inf
            Provider Name:      Realtek
            Class Name:         Extension
            Class GUID:         {e2f84ce7-8efa-411c-aa69-97454ca4cb57}
            Extension ID:       {7f7901fa-ea73-4a95-bada-55bf89f37009}
            Driver Version:     03/19/2019 1.0.0.8656
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            Published Name:     oem161.inf
            Original Name:      appleusb.inf
            Provider Name:      Apple, Inc.
            Class Name:         USBDevice
            Class GUID:         {88bae032-5a81-49f0-bc3d-a4ff138216d6}
            Driver Version:     04/25/2025 552.0.0.0
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            Published Name:     oem15.inf
            Original Name:      cannonlake-lpsystem.inf
            Provider Name:      INTEL
            Class Name:         System
            Class GUID:         {4d36e97d-e325-11ce-bfc1-08002be10318}
            Driver Version:     07/18/1968 10.1.15.3
            Signer Name:        Microsoft Windows Hardware Compatibility Publisher

            """;

        var drivers = GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.ParseEnumDrivers(win11Output);

        Assert.Equal(3, drivers.Count);
        Assert.Equal("oem92.inf", drivers[0].PublishedName);
        Assert.Equal("alexahpconfigrtk2", drivers[0].Name);
        Assert.Equal("Realtek", drivers[0].Provider);
        // The version token is split off the combined field and stays SemVer-comparable.
        Assert.Equal("1.0.0.8656", drivers[0].Version);
        Assert.True(Semver.TryParse(drivers[0].Version, out _));
        Assert.NotNull(drivers[0].Date);
        Assert.Equal("552.0.0.0", drivers[1].Version);
        Assert.Equal(2025, drivers[1].Date!.Value.Year);
        Assert.Equal("10.1.15.3", drivers[2].Version);
    }

    [Fact]
    public void PnpUtilHelper_ParsesLocalizedOutput()
    {
        if (!OperatingSystem.IsWindows())
            return;

        const string zhOutput = """

            发布名称:            oem3.inf
            原始名称:            hdaudio.inf
            提供程序名称:        Microsoft
            类名称:              媒体类
            驱动程序版本:        10.0.19041.1
            签名者:              Microsoft Windows
            文件路径:            C:\Windows\INF\hdaudio.inf
            日期:                2006/6/21

            """;

        var drivers = GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.ParseEnumDrivers(zhOutput);

        Assert.Single(drivers);
        Assert.Equal("oem3.inf", drivers[0].PublishedName);
        Assert.Equal("hdaudio", drivers[0].Name);
        Assert.Equal("10.0.19041.1", drivers[0].Version);
    }

    [Fact]
    public void PnpUtilHelper_ParsesEnumDevicesOutput()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Verbatim sample captured from `pnputil /enum-devices /connected` on Windows 11.
        const string devicesOutput = """

            Instance ID:                ACPI\INT0E0C\2&daba3ff&0
            Device Description:         Intel(R) Software Guard Extensions Device
            Class Name:                 System
            Class GUID:                 {4d36e97d-e325-11ce-bfc1-08002be10318}
            Manufacturer Name:          Intel
            Status:                     Started
            Driver Name:                oem100.inf

            Instance ID:                ROOT\DISPLAY\0000
            Device Description:         OrayIddDriver Device
            Class Name:                 Display
            Status:                     Error
            Problem Code:               CM_PROB_FAILED_POST_START
            Driver Name:                oem101.inf

            """;

        var devices = GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.ParseEnumDevices(devicesOutput);

        Assert.Equal(2, devices.Count);
        Assert.Equal("oem100.inf", devices[0].PublishedName);
        Assert.Equal("Started", devices[0].Status);
        Assert.Equal(@"ACPI\INT0E0C\2&daba3ff&0", devices[0].FilePath);
        Assert.Contains("Error", devices[1].Status);
        Assert.Contains("CM_PROB_FAILED_POST_START", devices[1].Status);
    }

    [Fact]
    public void PnpUtilHelper_ParsesUnknownLocalePositionally()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Simulated pnputil output in a locale outside the alias table: labels are garbage but
        // the block structure (published name, original name, "<date> <version>", provider) holds.
        const string unknownLocaleOutput = """

            XXXX:               oem55.inf
            YYYY:               foobar.inf
            ZZZZ:               Widget Corp
            WWWWW:              Devices
            VVVV:               5/6/2021 1.2.3.4
            UUUU:               Some Signer

            """;

        var drivers = GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.ParseEnumDrivers(unknownLocaleOutput);

        Assert.Single(drivers);
        Assert.Equal("oem55.inf", drivers[0].PublishedName);
        Assert.Equal("foobar", drivers[0].Name);
        Assert.Equal("1.2.3.4", drivers[0].Version);
    }

    [Fact]
    public void InstallStateStore_TrySaveLoad_RoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"drivelution_state_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            InstallStateStore.TrySave(new InstallState
            {
                PublishedName = "oem99.inf",
                OriginalName = "sample.inf",
                DkmsModule = "sample",
                DkmsVersion = "1.0",
                Platform = "Windows"
            }, dir);

            var state = InstallStateStore.Load(dir);
            Assert.NotNull(state);
            Assert.Equal("oem99.inf", state!.PublishedName);
            Assert.Equal("sample.inf", state.OriginalName);
            Assert.Equal("sample", state.DkmsModule);

            // Missing state file -> null (never throws).
            var empty = Path.Combine(Path.GetTempPath(), $"drivelution_state_{Guid.NewGuid():N}");
            Directory.CreateDirectory(empty);
            Assert.Null(InstallStateStore.Load(empty));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PnpUtilHelper_DetectsRebootRequirement()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var helperType = GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.ExitCodeRebootRequired;
        Assert.True(GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.IsRebootRequired(3010, string.Empty));
        Assert.True(GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.IsRebootRequired(0, "You must restart your computer to complete the operation."));
        Assert.True(GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.IsRebootRequired(0, "必须重新启动计算机才能完成此操作。"));
        Assert.False(GeneralUpdate.Drivelution.Windows.Helpers.PnpUtilHelper.IsRebootRequired(0, "Driver package added successfully."));
        Assert.Equal(3010, helperType);
    }

    #endregion

    #region Test helpers

    /// <summary>
    /// Concrete updater with configurable install behavior and installed-driver inventory.
    /// </summary>
    private class TestUpdater : BaseDriverUpdater
    {
        private readonly Func<CancellationToken, Task> _installAction;
        private readonly Func<CancellationToken, List<InstalledDriverInfo>>? _installedLookup;

        public TestUpdater(
            IDriverValidator validator,
            IDriverBackup backup,
            DrivelutionOptions? options,
            Func<CancellationToken, Task> installAction,
            Func<CancellationToken, List<InstalledDriverInfo>>? installedLookup = null)
            : base(validator, backup, options)
        {
            _installAction = installAction;
            _installedLookup = installedLookup;
        }

        protected override Task InstallCoreAsync(PipelineContext context, CancellationToken cancellationToken)
            => _installAction(cancellationToken);

        public override Task<List<InstalledDriverInfo>> GetInstalledDriversAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(_installedLookup?.Invoke(cancellationToken) ?? new List<InstalledDriverInfo>());
    }

    /// <summary>
    /// Updater whose post-install verification always fails — used to prove real rollback.
    /// </summary>
    private class RollbackTestUpdater : TestUpdater
    {
        public RollbackTestUpdater(
            IDriverValidator validator,
            IDriverBackup backup,
            DrivelutionOptions? options)
            : base(validator, backup, options, _ => Task.CompletedTask)
        {
        }

        protected override Task<bool> VerifyInstallationAsync(PipelineContext context, CancellationToken cancellationToken)
            => Task.FromResult(false);
    }

    /// <summary>
    /// Temp driver file + directory cleaned up on disposal.
    /// </summary>
    private sealed class TempDriver : IDisposable
    {
        public TempDriver(DriverInfo driver) => Driver = driver;

        public DriverInfo Driver { get; }

        public void Dispose() => Cleanup(Driver.FilePath);

        public static void Cleanup(string filePath)
        {
            try
            {
                var dir = Path.GetDirectoryName(filePath);
                if (Directory.Exists(dir) &&
                    Path.GetFileName(dir)?.StartsWith("drivelution_", StringComparison.Ordinal) == true)
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }

    #endregion
}
