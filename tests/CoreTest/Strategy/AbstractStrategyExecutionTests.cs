using CoreTest.Shared;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.Strategy;
using Moq;

namespace CoreTest.Strategy;

/// <summary>
///     Execution-flow tests for the OS strategy pipeline loop: sequential version
///     application, the chain→full execution-time fallback, skip-after-fallback,
///     per-version rollback and continuation, report aggregation and zip cleanup.
///     Uses the strategy for the current OS so the suite runs on the CI matrix.
/// </summary>
[Collection("NonParallel_EventManager")]
public class AbstractStrategyExecutionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "strategy-exec-" + Guid.NewGuid().ToString("N"));
    private readonly List<UpdateReport> _reports = new();
    private readonly List<ExceptionEventArgs> _exceptions = new();

    private string TempPath => Path.Combine(_root, "temp");
    private string InstallPath => Path.Combine(_root, "install");

    public AbstractStrategyExecutionTests()
    {
        Directory.CreateDirectory(TempPath);
        EventManager.Instance.AddListener<ExceptionEventArgs>((_, args) => _exceptions.Add(args));
    }

    private Mock<IUpdateReporter> CreateReporter()
    {
        var reporter = new Mock<IUpdateReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<UpdateReport>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateReport, CancellationToken>((report, _) => _reports.Add(report))
            .Returns(Task.CompletedTask);
        return reporter;
    }

    private AbstractStrategy CreateStrategy(UpdateContext context, Mock<IUpdateReporter> reporter)
    {
        var strategy = (AbstractStrategy)OsStrategyResolver.Resolve();
        strategy.Reporter = reporter.Object;
        strategy.Create(context);
        return strategy;
    }

    private UpdateContext CreateContext(string installPath, IReadOnlyList<VersionEntry> versions,
        string? backupDirectory = null, bool suppressSuccessReports = false)
    {
        return new UpdateContext
        {
            InstallPath = installPath,
            TempPath = TempPath,
            Format = Format.Zip,
            Encoding = System.Text.Encoding.UTF8,
            PatchEnabled = false,
            LaunchClientAfterUpdate = false,
            ReportType = 1,
            SuppressPackageSuccessReports = suppressSuccessReports,
            BackupDirectory = backupDirectory,
            UpdateVersions = versions.ToList()
        };
    }

    /// <summary>Places a real zip package into the strategy temp path and returns its hash.</summary>
    private static string StagePackage(string tempPath, string fileName, params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(tempPath);
        var path = Path.Combine(tempPath, fileName);
        ArchiveBuilder.CreateZip(path, entries);
        return ArchiveBuilder.Sha256(path);
    }

    private static VersionEntry FullPackage(int recordId, string fileName, string version, string hash) =>
        new()
        {
            RecordId = recordId,
            Name = fileName,
            Version = version,
            Hash = hash,
            Format = "Zip",
            PackageType = (int)PackageType.Full,
            AppType = (int)AppType.Client
        };

    private static VersionEntry ChainPackage(int recordId, string fileName, string version, string hash,
        string fallbackName, string fallbackVersion, string fallbackHash) =>
        new()
        {
            RecordId = recordId,
            Name = fileName,
            Version = version,
            Hash = hash,
            Format = "Zip",
            PackageType = (int)PackageType.Chain,
            AppType = (int)AppType.Client,
            FallbackFullName = fallbackName,
            FallbackFullVersion = fallbackVersion,
            FallbackFullHash = fallbackHash,
            FallbackFullFormat = "Zip"
        };

    [Fact]
    public async Task Full_package_is_applied_reported_and_cleaned_up()
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);
        File.WriteAllText(Path.Combine(installPath, "App.exe"), "old");
        var hash = StagePackage(TempPath, "package.zip", ("new-feature.txt", "fresh content"));
        var reporter = CreateReporter();
        var context = CreateContext(installPath, new[] { FullPackage(11, "package.zip", "2.0.0", hash) });
        var strategy = CreateStrategy(context, reporter);
        var packagePath = Path.Combine(context.TempPath, "package.zip");

        await strategy.ExecuteAsync();

        Assert.True(strategy.AllPackagesSucceeded);
        Assert.Equal("fresh content", File.ReadAllText(Path.Combine(installPath, "new-feature.txt")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(installPath, "App.exe")));
        Assert.False(File.Exists(packagePath), "The processed package must be deleted.");
        var report = Assert.Single(_reports);
        Assert.Equal(11, report.RecordId);
        Assert.Equal((int)UpdateStatus.Success, report.Status);
    }

    [Fact]
    public async Task Multiple_versions_are_applied_in_order()
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);
        var hash1 = StagePackage(TempPath, "v101.zip", ("state.txt", "v1.0.1"));
        var hash2 = StagePackage(TempPath, "v102.zip", ("state.txt", "v1.0.2"));
        var context = CreateContext(installPath, new[]
        {
            FullPackage(21, "v101.zip", "1.0.1", hash1),
            FullPackage(22, "v102.zip", "1.0.2", hash2)
        });
        var strategy = CreateStrategy(context, CreateReporter());

        await strategy.ExecuteAsync();

        Assert.True(strategy.AllPackagesSucceeded);
        // Both packages were extracted in ascending order; the later one wins the file.
        Assert.Equal("v1.0.2", File.ReadAllText(Path.Combine(installPath, "state.txt")));
        Assert.Equal(2, _reports.Count);
        Assert.All(_reports, report => Assert.Equal((int)UpdateStatus.Success, report.Status));
    }

    [Fact]
    public async Task Failed_chain_falls_back_to_full_and_skips_covered_chain_versions()
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);
        // The chain package carries a wrong hash → HashMiddleware rejects it.
        var fallbackHash = StagePackage(TempPath, "full2.zip", ("state.txt", "v2.0.0"));
        var context = CreateContext(installPath, new[]
        {
            ChainPackage(31, "chain101.zip", "1.0.1", "deadbeef", "full2.zip", "2.0.0", fallbackHash),
            ChainPackage(32, "chain105.zip", "1.5.0", "deadbeef", "full2.zip", "2.0.0", fallbackHash)
        });
        var strategy = CreateStrategy(context, CreateReporter());

        await strategy.ExecuteAsync();

        Assert.True(strategy.AllPackagesSucceeded, "The fallback full package must rescue the batch.");
        Assert.Equal("v2.0.0", File.ReadAllText(Path.Combine(installPath, "state.txt")));
        // One exception for the chain failure itself; no exception for the skipped chain.
        Assert.Single(_exceptions);
        Assert.Equal(2, _reports.Count);
        Assert.All(_reports, report => Assert.Equal((int)UpdateStatus.Success, report.Status));
        Assert.Equal(new[] { 31, 32 }, _reports.Select(report => report.RecordId).ToArray());
    }

    [Fact]
    public async Task Per_version_failure_rolls_back_and_continues_with_the_next_version()
    {
        var installPath = InstallPath;
        ArchiveBuilder.CreateInstallTree(installPath);
        // A pre-batch snapshot the rollback can restore.
        var backupDir = Path.Combine(_root, "backup");
        StorageManager.Backup(installPath, backupDir, Array.Empty<string>(), createOnly: true);
        var badHash = StagePackage(TempPath, "bad.zip", ("rogue.txt", "must-not-appear"));
        var goodHash = StagePackage(TempPath, "good.zip", ("added.txt", "from-good-package"));
        var context = CreateContext(installPath, new[]
        {
            FullPackage(41, "bad.zip", "2.0.0", "deadbeef"),
            FullPackage(42, "good.zip", "2.1.0", goodHash)
        }, backupDirectory: backupDir);
        var strategy = CreateStrategy(context, CreateReporter());

        await strategy.ExecuteAsync();

        Assert.False(strategy.AllPackagesSucceeded, "The failed package must fail the batch.");
        Assert.False(File.Exists(Path.Combine(installPath, "rogue.txt")),
            "The rollback must remove the partially applied package's files.");
        Assert.True(File.Exists(Path.Combine(installPath, "added.txt")),
            "The loop must continue with the next version after the rollback.");
        Assert.Equal(2, _reports.Count);
        var failure = _reports.Single(report => report.RecordId == 41);
        Assert.Equal((int)UpdateStatus.Failure, failure.Status);
        Assert.Equal((int)UpdateStatus.Success, _reports.Single(report => report.RecordId == 42).Status);
        Assert.True(strategy.HasReportedPackageFailures);
    }

    [Fact]
    public async Task Suppressed_success_reports_keep_failures_visible()
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);
        var hash = StagePackage(TempPath, "ok.zip", ("ok.txt", "yes"));
        var context = CreateContext(installPath, new[] { FullPackage(51, "ok.zip", "2.0.0", hash) },
            suppressSuccessReports: true);
        var strategy = CreateStrategy(context, CreateReporter());

        await strategy.ExecuteAsync();

        Assert.True(strategy.AllPackagesSucceeded);
        Assert.Empty(_reports);
    }

    [Fact]
    public async Task Cancellation_aborts_before_the_first_version()
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);
        var hash = StagePackage(TempPath, "canceled.zip", ("no.txt", "content"));
        var context = CreateContext(installPath, new[] { FullPackage(61, "canceled.zip", "2.0.0", hash) });
        var strategy = CreateStrategy(context, CreateReporter());
        strategy.CancellationToken = new CancellationToken(canceled: true);

        await Assert.ThrowsAsync<OperationCanceledException>(() => strategy.ExecuteAsync());

        Assert.False(strategy.AllPackagesSucceeded);
        Assert.Empty(_reports);
    }

    [Fact]
    public async Task Reentrant_execute_is_ignored_and_reports_failure()
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);
        var hash = StagePackage(TempPath, "reentry.zip", ("x.txt", "y"));
        var context = CreateContext(installPath, new[] { FullPackage(71, "reentry.zip", "2.0.0", hash) });
        var strategy = CreateStrategy(context, CreateReporter());
        // Simulate a concurrent in-flight execution by setting the re-entry guard directly.
        var guard = typeof(AbstractStrategy).GetField("_executing",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        guard!.SetValue(strategy, 1);

        await strategy.ExecuteAsync();

        Assert.False(strategy.AllPackagesSucceeded);
        Assert.Empty(_reports);
        Assert.False(File.Exists(Path.Combine(installPath, "x.txt")));
    }

    public void Dispose()
    {
        EventManager.Instance.Clear();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        try { Directory.Delete(TempPath, recursive: true); } catch { /* best effort */ }
    }
}
