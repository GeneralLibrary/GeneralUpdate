using CoreTest.Shared;
using GeneralUpdate.Core;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download;
using GeneralUpdate.Core.Download.Abstractions;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Ipc;
using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.Strategy;
using Moq;

namespace CoreTest.Strategy;

/// <summary>
///     Scenario-level tests for the client workflow: the None/UpgradeOnly/MainOnly
///     decision branches, the empty-plan abort guard, and the known-failed-version
///     guard. Download source, executor and reporter are faked; the archive payloads
///     are real zips so the in-place apply runs the true pipeline.
/// </summary>
[Collection("NonParallel_EventManager")]
public class ClientStrategyScenariosTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scenario-" + Guid.NewGuid().ToString("N"));
    private readonly List<UpdateReport> _reports = new();
    private readonly List<UpdateInfoEventArgs> _updateInfos = new();

    public ClientStrategyScenariosTests()
    {
        EventManager.Instance.AddListener<UpdateInfoEventArgs>((_, args) => _updateInfos.Add(args));
    }

    private string InstallPath(string name) => Path.Combine(_root, name);

    private ClientStrategy CreateStrategy(UpdateContext context, string installPath,
        IReadOnlyList<DownloadAsset> assets, Action<string, string> downloadInto)
    {
        Directory.CreateDirectory(installPath);
        var source = new Mock<IDownloadSource>();
        source.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DownloadSourceResult
            {
                Assets = assets,
                HasMainUpdate = assets.Any(a => (a.AppType ?? (int)AppType.Client) == (int)AppType.Client),
                HasUpgradeUpdate = assets.Any(a => a.AppType == (int)AppType.Upgrade)
            });
        var reporter = new Mock<IUpdateReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<UpdateReport>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateReport, CancellationToken>((report, _) => _reports.Add(report))
            .Returns(Task.CompletedTask);
        var executor = new Mock<IDownloadExecutor>();
        executor.Setup(e => e.ExecuteAsync(It.IsAny<DownloadAsset>(), It.IsAny<string>(),
                It.IsAny<IProgress<DownloadProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((DownloadAsset asset, string path, IProgress<DownloadProgress>? _, CancellationToken _) =>
            {
                downloadInto(asset.Name, path);
                return Task.FromResult(new DownloadResult(asset, path, new FileInfo(path).Length,
                    TimeSpan.Zero, 0, true, null));
            });

        var strategy = new ClientStrategy
        {
            DownloadSource = source.Object,
            Reporter = reporter.Object,
            ProcessContractProvider = new EncryptedFileProcessContractProvider(
                Path.Combine(_root, "ipc"))
        };
        strategy.SetDownloadExecutor(executor.Object);
        strategy.Create(context);
        return strategy;
    }

    private static UpdateContext CreateContext(string installPath, string clientVersion = "1.0.0")
    {
        return new UpdateContext
        {
            UpdateUrl = "https://example.test/update",
            AppSecretKey = "test-key",
            MainAppName = "App.exe",
            UpdateAppName = "Update.exe",
            InstallPath = installPath,
            ClientVersion = clientVersion,
            Format = Format.Zip,
            Encoding = System.Text.Encoding.UTF8,
            PatchEnabled = false,
            LaunchClientAfterUpdate = false
        };
    }

    private static DownloadAsset MainAsset(string fileName, string version, string hash, int recordId = 101) =>
        new(fileName, $"https://example.test/{fileName}", 100, hash, version,
            AppType: (int)AppType.Client, PackageType: (int)PackageType.Full, RecordId: recordId);

    private static DownloadAsset UpgradeAsset(string fileName, string version, string hash, int recordId = 202) =>
        new(fileName, $"https://example.test/{fileName}", 100, hash, version,
            AppType: (int)AppType.Upgrade, PackageType: (int)PackageType.Full, RecordId: recordId);

    /// <summary>Serves a real zip package for any download request.</summary>
    private static void CopyPackage(string packagePath, string target) =>
        File.Copy(packagePath, target, overwrite: true);

    [Fact]
    public async Task No_update_aborts_with_a_404_notification_and_no_journal()
    {
        var installPath = InstallPath("none");
        var strategy = CreateStrategy(CreateContext(installPath), installPath,
            Array.Empty<DownloadAsset>(), (_, _) => throw new InvalidOperationException("nothing to download"));

        await strategy.ExecuteAsync();

        Assert.False(strategy.HasPreparedClientUpdate);
        var info = Assert.Single(_updateInfos);
        Assert.Equal(404, info.Info!.Code);
        Assert.Empty(_reports);
        Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
    }

    [Fact]
    public async Task Upgrade_only_update_applies_in_place_without_journal_or_ipc()
    {
        var installPath = InstallPath("upgrade-only");
        var updaterDir = Path.Combine(installPath, "updater");
        Directory.CreateDirectory(updaterDir);
        File.WriteAllText(Path.Combine(updaterDir, "Update.exe"), "old-updater");
        var packagePath = Path.Combine(_root, "upgrade.zip");
        ArchiveBuilder.CreateZip(packagePath, ("Update.exe", "new-updater-2.0.0"));
        var hash = ArchiveBuilder.Sha256(packagePath);
        var context = CreateContext(installPath);
        context.UpdatePath = "updater";
        var strategy = CreateStrategy(context, installPath,
            new[]
            {
                new DownloadAsset("upgrade.zip", "https://example.test/upgrade.zip",
                    new FileInfo(packagePath).Length, hash, "2.0.0",
                    AppType: (int)AppType.Upgrade, PackageType: (int)PackageType.Full, RecordId: 202)
            },
            (_, target) => CopyPackage(packagePath, target));

        await strategy.ExecuteAsync();

        Assert.False(strategy.HasPreparedClientUpdate, "Upgrade-only updates stage nothing for the client.");
        Assert.Equal("new-updater-2.0.0",
            File.ReadAllText(Path.Combine(updaterDir, "Update.exe")));
        Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
        Assert.Contains(_reports, report => report.Status == (int)UpdateStatus.Success);
    }

    [Fact]
    public async Task Main_only_update_stages_the_contract_and_drives_the_journal_to_ready()
    {
        var installPath = InstallPath("main-only");
        ArchiveBuilder.CreateInstallTree(installPath);
        var packagePath = Path.Combine(_root, "main.zip");
        ArchiveBuilder.CreateZip(packagePath, ("added.txt", "staged-by-client"));
        var context = CreateContext(installPath);
        var strategy = CreateStrategy(context, installPath,
            new[] { MainAsset("main.zip", "2.0.0", ArchiveBuilder.Sha256(packagePath)) },
            (_, target) => File.Copy(packagePath, target, overwrite: true));

        await strategy.ExecuteAsync();

        Assert.True(strategy.HasPreparedClientUpdate);
        var record = new DurableUpdateAttemptStore(installPath).FindActiveAttempt();
        Assert.NotNull(record);
        Assert.Equal(UpdateAttemptPhase.Ready, record!.Phase);
        Assert.True(Directory.Exists(record.PackageDirectory));
        Assert.True(File.Exists(Path.Combine(record.PackageDirectory!, "main.zip")),
            "The downloaded package must be staged in the attempt package directory.");
        // The IPC contract is published before MarkReady so recovery can rely on it.
        // The test injects a literal IPC directory, so the contract lands there.
        var contractPath = Path.Combine(_root, "ipc", "process_info.enc");
        Assert.True(File.Exists(contractPath), "The contract file must exist while the attempt is Ready.");
        // The success report is suppressed until the health confirmation concludes.
        Assert.DoesNotContain(_reports, report => report.Status == (int)UpdateStatus.Success);
    }

    [Fact]
    public async Task Empty_plan_aborts_instead_of_staging_an_empty_upgrade_cycle()
    {
        var installPath = InstallPath("empty-plan");
        // The asset satisfies HasUpdate (2.0.0 > 1.0.0) but its MinClientVersion excludes
        // the local client from the plan → HasUpdate says "update", Build returns empty.
        var strategy = CreateStrategy(CreateContext(installPath), installPath,
            new[]
            {
                new DownloadAsset("future.zip", "https://example.test/future.zip", 100, "hash", "2.0.0",
                    AppType: (int)AppType.Client, PackageType: (int)PackageType.Full, RecordId: 301,
                    MinClientVersion: "9.9.9")
            },
            (_, _) => throw new InvalidOperationException("nothing should be downloaded"));

        await strategy.ExecuteAsync();

        Assert.False(strategy.HasPreparedClientUpdate);
        var info = Assert.Single(_updateInfos);
        Assert.Equal(404, info.Info!.Code);
        Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
    }

    [Fact]
    public async Task Known_failed_version_blocks_a_new_attempt_and_consumes_the_marker()
    {
        var installPath = InstallPath("failed-version");
        ArchiveBuilder.CreateInstallTree(installPath);
        Environments.SetEnvironmentVariable("UpgradeFail", "2.0.0", installPath);
        var strategy = CreateStrategy(CreateContext(installPath), installPath,
            new[] { MainAsset("bad.zip", "2.0.0", "deadbeef") },
            (_, _) => throw new InvalidOperationException("nothing should be downloaded"));

        await strategy.ExecuteAsync();

        Assert.False(strategy.HasPreparedClientUpdate);
        // The update-started report fires before the guard; no attempt outcome may follow.
        Assert.DoesNotContain(_reports, report => report.Status == (int)UpdateStatus.Success);
        Assert.DoesNotContain(_reports, report => report.Status == (int)UpdateStatus.Failure);
        Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
        // The marker is consumed by the read: a second cycle would retry normally.
        Assert.Equal(string.Empty, Environments.GetEnvironmentVariable("UpgradeFail", installPath));
    }

    public void Dispose()
    {
        EventManager.Instance.Clear();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
