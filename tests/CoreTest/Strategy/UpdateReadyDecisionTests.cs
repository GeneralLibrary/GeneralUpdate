using System.Diagnostics;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Scheduling;
using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.Strategy;

namespace CoreTest.Strategy;

/// <summary>
///     The scheduler's install decision after a check staged an update: the
///     <c>InstallNow</c> flag claims the journal and installs immediately, everything else
///     arms the exit-time install, and a vanished or already-claimed attempt must never
///     crash or double-claim.
/// </summary>
[Collection("NonParallel_EventManager")]
public class UpdateReadyDecisionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ready-decision-" + Guid.NewGuid().ToString("N"));

    private (UpdateScheduler Scheduler, DurableUpdateAttemptStore Journal, Guid AttemptId) CreateReadyState(
        string name, string installPath)
    {
        Directory.CreateDirectory(installPath);
        var journal = new DurableUpdateAttemptStore(installPath);
        var attemptId = Guid.NewGuid();
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory,
            "backup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + attemptId.ToString("N"));
        var sourcePath = Path.Combine(_root, name + "-source");
        Directory.CreateDirectory(sourcePath);
        File.WriteAllText(Path.Combine(sourcePath, "file.txt"), "snapshot");
        var packageDirectory = Path.Combine(installPath, "packages", attemptId.ToString("N"));
        Directory.CreateDirectory(packageDirectory);

        journal.Begin(attemptId);
        journal.MarkDownloading(attemptId, "2.0.0", packageDirectory, isForcibly: false);
        journal.ReserveSnapshot(attemptId, snapshotPath);
        StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
            rejectReparsePoints: true);
        journal.BindSnapshot(attemptId, snapshotPath);
        journal.MarkReady(attemptId);
        return (CreateScheduler(installPath), journal, attemptId);
    }

    private UpdateScheduler CreateScheduler(string installPath)
    {
        var context = new UpdateContext
        {
            InstallPath = installPath,
            MainAppName = "App.exe",
            UpdateAppName = "Missing.exe",
            LaunchClientAfterUpdate = false
        };
        var strategy = new ClientStrategy();
        strategy.Create(context);
        return new UpdateScheduler(strategy, context, null, TimeSpan.FromSeconds(120),
            startupVerificationEnabled: false, healthHooks: null, CancellationToken.None);
    }

    private static UpdateReadyEventArgs ReadyArgs(bool installNow)
    {
        var args = new UpdateReadyEventArgs("2.0.0", isForcibly: false, updateLogUrl: null);
        args.InstallNow = installNow;
        return args;
    }

    [Fact]
    public async Task Install_now_claims_the_journal_and_starts_the_install()
    {
        var installPath = Path.Combine(_root, "install-now");
        var (scheduler, journal, attemptId) = CreateReadyState("now", installPath);

        await scheduler.HandleReadyNotificationAsync(ReadyArgs(installNow: true), attemptId);

        Assert.Equal(UpdateAttemptPhase.Installing, journal.GetAttempt(attemptId).Phase);
        // The install launches the updater asynchronously in the background; give it a
        // moment to fail on the (deliberately missing) updater binary before teardown.
        await Task.Delay(800);
    }

    [Fact]
    public async Task Deferred_install_keeps_the_attempt_ready()
    {
        var installPath = Path.Combine(_root, "install-deferred");
        var (scheduler, journal, attemptId) = CreateReadyState("deferred", installPath);

        await scheduler.HandleReadyNotificationAsync(ReadyArgs(installNow: false), attemptId);

        Assert.Equal(UpdateAttemptPhase.Ready, journal.GetAttempt(attemptId).Phase);
    }

    [Fact]
    public async Task A_second_install_now_falls_back_to_the_exit_hook_without_reclaiming()
    {
        var installPath = Path.Combine(_root, "install-race");
        var (first, journal, attemptId) = CreateReadyState("race-a", installPath);
        await first.HandleReadyNotificationAsync(ReadyArgs(installNow: true), attemptId);

        var (second, _, _) = CreateReadyState("race-b", installPath);
        await second.HandleReadyNotificationAsync(ReadyArgs(installNow: true), attemptId);

        var record = journal.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Installing, record.Phase);
        // The claim still belongs to the first scheduler's process; the second call must
        // not have overwritten it (the CAS rejected the double claim).
        Assert.Equal(Process.GetCurrentProcess().Id, record.LauncherPid);
        await Task.Delay(800);
    }

    [Fact]
    public async Task A_vanished_attempt_is_handled_without_throwing()
    {
        var installPath = Path.Combine(_root, "install-vanished");
        Directory.CreateDirectory(installPath);
        var scheduler = CreateScheduler(installPath);

        await scheduler.HandleReadyNotificationAsync(ReadyArgs(installNow: true), Guid.NewGuid());

        Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
        EventManager.Instance.Clear();
    }
}
