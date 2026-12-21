using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Hooks;
using GeneralUpdate.Core.Scheduling;
using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.Strategy;
using Xunit;

namespace CoreTest.Scheduling;

/// <summary>
/// Direct coverage for the <see cref="UpdateScheduler"/> orchestration layer: the startup
/// self-check outcomes (rollback handed to a relaunched updater, in-process fallback when
/// the updater cannot launch, healthy commit, disabled verification), and the terminal
/// journal cleanup driven by on-disk phases rather than possibly-stale records.
/// </summary>
public sealed class UpdateSchedulerRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "scheduler-recovery-" + Guid.NewGuid().ToString("N"));

    private sealed class RecordingReporter : IUpdateReporter
    {
        public List<UpdateReport> Reports { get; } = new();

        public Task ReportAsync(UpdateReport report, CancellationToken token = default)
        {
            lock (Reports) Reports.Add(report);
            return Task.CompletedTask;
        }
    }

    private sealed class UnhealthyHooks : IStartupHealthHooks
    {
        public Task<bool> OnStartupSelfCheckAsync(HookContext ctx) => Task.FromResult(false);
    }

    private sealed class HealthyHooks : IStartupHealthHooks
    {
        public Task<bool> OnStartupSelfCheckAsync(HookContext ctx) => Task.FromResult(true);
    }

    private sealed class ThrowingHooks : IStartupHealthHooks
    {
        public Task<bool> OnStartupSelfCheckAsync(HookContext ctx) => throw new InvalidOperationException("self-check boom");
    }

    /// <summary>
    /// Drives an attempt through Downloading → snapshot binding → Ready → Installing →
    /// Verifying, with a post-install inventory that contains one file the snapshot does
    /// not have (so a rollback must delete it) and report ids for the outcome report.
    /// </summary>
    private (DurableUpdateAttemptStore Store, Guid AttemptId, string InstallPath, string SnapshotPath, string StateRoot)
        CreateVerifyingAttempt(string installPath, string targetVersion = "2.0.0")
    {
        Directory.CreateDirectory(installPath);
        var stateRoot = UpdateStateDirectory.ForInstall(installPath, Path.Combine(_root, "state-" + Guid.NewGuid().ToString("N")));
        var store = new DurableUpdateAttemptStore(installPath);
        var attemptId = store.BeginAttempt();
        var packageDirectory = UpdateStateDirectory.PackagesDirectory(stateRoot, attemptId);
        store.MarkDownloading(attemptId, targetVersion, packageDirectory, isForcibly: false, ownerPid: 0);

        // Snapshot = the pre-update ("old") state of the installation.
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory, "backup-" + attemptId.ToString("N"));
        Directory.CreateDirectory(snapshotPath);
        File.WriteAllText(Path.Combine(snapshotPath, "app.dll"), "OLD");
        store.ReserveSnapshot(attemptId, snapshotPath);
        store.BindSnapshot(attemptId, snapshotPath);

        store.MarkReady(attemptId);
        store.ClaimInstalling(attemptId, launcherPid: 0);

        // The new version on disk plus a file only the new version introduced.
        File.WriteAllText(Path.Combine(installPath, "app.dll"), "NEW");
        File.WriteAllText(Path.Combine(installPath, "introduced-by-new.txt"), "NEW-only");
        var postInstallHash = PostInstallPathsManifest.CreateAndPublish(installPath, attemptId, installPath);

        store.MarkVerifying(attemptId, TimeSpan.FromMinutes(2), postInstallHash, reportRecordId: 42, reportRecordType: 1);
        return (store, attemptId, installPath, snapshotPath, stateRoot);
    }

    private static UpdateContext BuildContext(string installPath, string stateRoot, string? updatePath, string updateAppName)
        => new()
        {
            InstallPath = installPath,
            StateDirectory = stateRoot,
            ClientVersion = "2.0.0",
            LastVersion = "2.0.0",
            MainAppName = "app.exe",
            UpdateAppName = updateAppName,
            UpdatePath = updatePath,
        };

    private static UpdateScheduler BuildScheduler(UpdateContext config, ClientStrategy strategy, IStartupHealthHooks? hooks,
        bool startupVerificationEnabled = true)
        => new(strategy, config, pollInterval: null, healthTimeout: TimeSpan.FromMinutes(2),
            startupVerificationEnabled, hooks, CancellationToken.None);

    [Fact]
    public async Task Unhealthy_self_check_hands_rollback_to_a_relaunched_updater_and_exits()
    {
        // The updater stub is the bare StartupHealthProbe host, which (without arguments)
        // exits cleanly — the scheduler only needs Process.Start to succeed before it
        // hands the fenced restore over and exits this process.
        var installPath = Path.Combine(_root, "install-handoff");
        var (store, attemptId, _, snapshotPath, stateRoot) = CreateVerifyingAttempt(installPath);
        var reporter = new RecordingReporter();
        var strategy = new ClientStrategy { Reporter = reporter };
        var config = BuildContext(installPath, stateRoot, AppContext.BaseDirectory,
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "StartupHealthProbe.exe" : "StartupHealthProbe");
        strategy.Create(config);
        var scheduler = BuildScheduler(config, strategy, new UnhealthyHooks());

        var reachedTerminalOutcome = await scheduler.RunStartupVerificationAsync(store.GetAttempt(attemptId));

        // The updater relaunch succeeded, so this call handed the fenced restore over and
        // the process is exiting — no in-process restore may have touched the scene.
        Assert.False(reachedTerminalOutcome);
        var after = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Verifying, after.Phase);
        Assert.Equal(0, after.Fence);
        Assert.Equal(Environment.ProcessId, after.LauncherPid);
        Assert.Equal("NEW", File.ReadAllText(Path.Combine(installPath, "app.dll")));
        Assert.True(File.Exists(Path.Combine(installPath, "introduced-by-new.txt")));
        Assert.True(Directory.Exists(snapshotPath));
        Assert.Empty(reporter.Reports);
    }

    [Fact]
    public async Task Unhealthy_self_check_falls_back_to_in_process_restore_when_the_updater_cannot_launch()
    {
        var installPath = Path.Combine(_root, "install-fallback");
        var (store, attemptId, _, snapshotPath, stateRoot) = CreateVerifyingAttempt(installPath);
        var reporter = new RecordingReporter();
        var strategy = new ClientStrategy { Reporter = reporter };
        var config = BuildContext(installPath, stateRoot, updatePath: null, updateAppName: "missing-updater.exe");
        strategy.Create(config);
        var scheduler = BuildScheduler(config, strategy, new UnhealthyHooks());

        var reachedTerminalOutcome = await scheduler.RunStartupVerificationAsync(store.GetAttempt(attemptId));

        Assert.True(reachedTerminalOutcome);
        // A terminal attempt's journal is removed from disk (on-disk phase decides), so
        // the rolled-back outcome is asserted through the scene: the snapshot content is
        // back, the introduced file is gone (only a rollback removes it), the failure
        // marker is written and the outcome report carries Failure.
        Assert.Throws<FileNotFoundException>(() => store.GetAttempt(attemptId));
        Assert.Null(store.FindActiveAttempt());
        Assert.Equal("OLD", File.ReadAllText(Path.Combine(installPath, "app.dll")));
        Assert.False(File.Exists(Path.Combine(installPath, "introduced-by-new.txt")));
        Assert.Equal("2.0.0", Environments.GetEnvironmentVariable("UpgradeFail", installPath));
        var report = Assert.Single(reporter.Reports);
        Assert.Equal(42, report.RecordId);
        Assert.Equal((int)UpdateStatus.Failure, report.Status);
    }

    [Fact]
    public async Task Self_check_exceptions_are_treated_as_unhealthy()
    {
        var installPath = Path.Combine(_root, "install-throwing");
        var (store, attemptId, _, _, stateRoot) = CreateVerifyingAttempt(installPath);
        var reporter = new RecordingReporter();
        var strategy = new ClientStrategy { Reporter = reporter };
        var config = BuildContext(installPath, stateRoot, updatePath: null, updateAppName: "missing-updater.exe");
        strategy.Create(config);
        var scheduler = BuildScheduler(config, strategy, new ThrowingHooks());

        var reachedTerminalOutcome = await scheduler.RunStartupVerificationAsync(store.GetAttempt(attemptId));

        Assert.True(reachedTerminalOutcome);
        // Throwing hooks are treated as unhealthy: the attempt ended rolled back and its
        // journal was cleaned (the on-disk phase decided, not the stale caller record).
        Assert.Throws<FileNotFoundException>(() => store.GetAttempt(attemptId));
        Assert.Equal("OLD", File.ReadAllText(Path.Combine(installPath, "app.dll")));
        Assert.Equal((int)UpdateStatus.Failure, Assert.Single(reporter.Reports).Status);
    }

    [Fact]
    public async Task Healthy_self_check_commits_cleans_artifacts_and_reports_success()
    {
        var installPath = Path.Combine(_root, "install-commit");
        var (store, attemptId, _, snapshotPath, stateRoot) = CreateVerifyingAttempt(installPath);
        var reporter = new RecordingReporter();
        var strategy = new ClientStrategy { Reporter = reporter };
        var config = BuildContext(installPath, stateRoot, updatePath: null, updateAppName: "missing-updater.exe");
        strategy.Create(config);
        var scheduler = BuildScheduler(config, strategy, new HealthyHooks());

        var reachedTerminalOutcome = await scheduler.RunStartupVerificationAsync(store.GetAttempt(attemptId));

        Assert.True(reachedTerminalOutcome);
        // The commit removed every attempt artifact, including the journal file itself
        // (the cleanup re-reads the on-disk phase, so the caller's stale Verifying
        // record must not keep it alive).
        Assert.Throws<FileNotFoundException>(() => store.GetAttempt(attemptId));
        Assert.Null(store.FindActiveAttempt());
        Assert.False(Directory.Exists(snapshotPath));
        Assert.False(Directory.Exists(Path.Combine(_root, "install-commit", ".backups", "backup-" + attemptId.ToString("N"))));
        Assert.True(File.Exists(Path.Combine(installPath, "introduced-by-new.txt")));
        var report = Assert.Single(reporter.Reports);
        Assert.Equal(42, report.RecordId);
        Assert.Equal((int)UpdateStatus.Success, report.Status);
        Assert.Equal(1, report.Type);
    }

    [Fact]
    public async Task Disabled_startup_verification_leaves_the_confirmation_to_the_host()
    {
        var installPath = Path.Combine(_root, "install-disabled");
        var (store, attemptId, _, snapshotPath, stateRoot) = CreateVerifyingAttempt(installPath);
        var reporter = new RecordingReporter();
        var strategy = new ClientStrategy { Reporter = reporter };
        var config = BuildContext(installPath, stateRoot, updatePath: null, updateAppName: "missing-updater.exe");
        strategy.Create(config);
        var scheduler = BuildScheduler(config, strategy, hooks: null, startupVerificationEnabled: false);

        var reachedTerminalOutcome = await scheduler.RunStartupVerificationAsync(store.GetAttempt(attemptId));

        Assert.False(reachedTerminalOutcome);
        var after = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Verifying, after.Phase);
        Assert.Equal(0, after.Fence);
        Assert.True(Directory.Exists(snapshotPath));
        Assert.Empty(reporter.Reports);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}
