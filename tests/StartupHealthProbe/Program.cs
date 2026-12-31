using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.Hooks;
using System.Diagnostics;
using System.Linq;

// The E2E tests copy this probe's apphost into the installation tree as the updater
// executable ("StartupHealthProbe.exe"). The framework launches it with no command-line
// arguments, so the role is supplied through an environment variable instead and parsed
// through the very same argument handling below.
if (args.Length == 0)
{
    var appRole = Environment.GetEnvironmentVariable("GU_APP_ROLE");
    var envRole = Environment.GetEnvironmentVariable("GU_PROBE_ROLE");
    if (string.IsNullOrWhiteSpace(envRole))
    {
        if (string.Equals(appRole, "wait", StringComparison.Ordinal))
        {
            // A "new version" that never confirms and never exits: the guardian's
            // verification deadline rolls it back (RollBackAsync stops it first).
            Thread.Sleep(Timeout.Infinite);
            return;
        }
        if (string.Equals(appRole, "crash", StringComparison.Ordinal))
        {
            // A "new version" that crashes right away: the guardian sees the non-zero
            // exit code and rolls the attempt back. Preferred over the hanging variant
            // because the process does not hold the caller's stdout pipes open.
            Environment.ExitCode = 3;
            return;
        }
        // Launched bare (e.g. as a rollback stub by the scheduler tests, which only needs
        // Process.Start to succeed): do nothing and exit cleanly.
        return;
    }
    args = envRole.Split(' ', StringSplitOptions.RemoveEmptyEntries);
}

if (args.Length >= 4 && args[0] == "client-launch")
{
    // Real client flow against a local test server: manifest discovery → version check →
    // download → package staging → IPC contract → journal Ready → the install decision
    // (immediate via UpdateReady.InstallNow, deferred to process exit, or a fresh-version
    // startup that runs the health confirmation path).
    var updateUrl = args[1];
    var installPath = args[2];
    var signalPath = args[3];
    var rawMode = args.Length > 4 ? args[4] : "ready";
    // "-hold" suffix: after staging, park the process forever instead of returning.
    // A graceful exit would fire the exit-time install hook, claim the attempt and
    // launch the updater — racing any test that wants to drive the updater itself.
    // Hold-mode probes are killed by the test, so the attempt stays Ready and the
    // contract stays in place for the test's own updater launch.
    var hold = rawMode.EndsWith("-hold", StringComparison.Ordinal);
    var mode = hold ? rawMode[..^"-hold".Length] : rawMode;


    // This probe may auto-launch the updater process (immediate install, install-on-exit,
    // or the rollback handover). The framework starts that process with no arguments, so
    // pre-seed the role the child probe should run.
    Environment.SetEnvironmentVariable("GU_PROBE_ROLE", "attempt-apply");
    if (mode == "selfcheck-fail")
    {
        // The "new version" launched by the guardian hangs: the verification deadline
        // passes, RollBackAsync stops it and restores the snapshot.
        Environment.SetEnvironmentVariable("GU_APP_ROLE", "wait");
    }

    var bootstrap = new GeneralUpdateBootstrap();
    if (mode == "selfcheck-fail")
    {
        // The failing self-check needs the verification handover: in guardian mode
        // (the default) a clean child exit would commit without any self-check.
        bootstrap.StartupHealthHooks<FailingSelfCheckHooks>();
        bootstrap.SetOption(Option.LaunchClientAfterUpdate, false);
    }
    if (mode == "installnow")
        bootstrap.AddListenerUpdateReady((_, readyArgs) => readyArgs.InstallNow = true);

    var request = new UpdateRequest
    {
        UpdateUrl = updateUrl,
        AppSecretKey = "test-key",
        MainAppName = "App.exe",
        InstallPath = installPath,
        // Reports travel to a sibling endpoint on the same test server.
        ReportUrl = new Uri(new Uri(updateUrl), "./report").ToString(),
        // Keep the updater runtime out of snapshots: the updater process locks its own
        // files, so a rollback must never try to overwrite them.
        Files = new List<string> { "App.exe", "*.deps.json", "*.runtimeconfig.json" },
        Directories = new List<string> { "updater" }
    };
    if (mode.StartsWith("poll:", StringComparison.Ordinal))
    {
        var interval = TimeSpan.FromSeconds(int.Parse(mode.AsSpan(5)));
        bootstrap.SetOption(Option.PollInterval, interval);
    }
    bootstrap.SetConfig(request);
    bootstrap.SetOption(Option.AppType, AppType.Client);
    await bootstrap.LaunchAsync();

    var signal = mode switch
    {
        "confirm" => bootstrap.ConfirmHealthy() ? "confirmed" : "confirm-rejected",
        _ => "launched"
    };
    File.WriteAllText(signalPath, signal);
    if (mode == "installnow")
    {
        // The immediate install launched the updater and requested this process to exit;
        // give the updater a moment to read the contract before the graceful shutdown lands.
        Thread.Sleep(TimeSpan.FromSeconds(15));
    }
    if (hold)
        Thread.Sleep(Timeout.Infinite);
    return;
}

if (args.Length == 1 && args[0] == "attempt-apply")
{
    // Full updater flow: contract is read inside LaunchAsync for the Upgrade role;
    // the journal decides between apply, verification guard and rollback. The role
    // variable is cleared first so any process this updater launches (e.g. the new
    // version in guardian mode) runs bare instead of recursing into the updater role.
    Environment.SetEnvironmentVariable("GU_PROBE_ROLE", null);
    await new GeneralUpdateBootstrap()
        .SetOption(Option.AppType, AppType.Upgrade)
        .LaunchAsync();
    Console.WriteLine("applied");
    return;
}

if (args.Length == 3 && args[0] == "attempt-apply-ordered")
{
    // The contract is read inside LaunchAsync for the Upgrade role.
    using var client = new HttpClient();
    await new GeneralUpdateBootstrap()
        .SetOption(Option.AppType, AppType.Upgrade)
        .UpdateReporter(new OrderedUpdateReporter(args[1], client, args[2], "test-tenant/database", true))
        .LaunchAsync();
    Console.WriteLine("applied");
    return;
}

if (args.Length == 3 && args[0] == "attempt-replay-ordered")
{
    using var client = new HttpClient();
    await new OrderedUpdateReporter(args[1], client, args[2], "test-tenant/database", true).ReplayAsync();
    Console.WriteLine("replayed");
    return;
}

if (args.Length == 3 && args[0] == "attempt-read")
{
    var record = new DurableUpdateAttemptStore(args[1]).GetAttempt(Guid.Parse(args[2]));
    Console.WriteLine($"{record.Status}|{record.SnapshotPath}|{record.Fence}|{record.SnapshotManifestHash}");
    return;
}

if (args.Length == 4 && args[0] == "attempt-begin-live")
{
    // Cross-process single-flight scenario A: this probe creates a fresh attempt it owns
    // (its own pid + start time are journalled) and stays alive, so the test process can
    // verify that a second instance yields to a live owner.
    var record = new DurableUpdateAttemptStore(args[1]).TryBeginDownloadingAttempt(
        UpdateStateDirectory.ForInstall(args[1], args[2]), "2.0.0", isForcibly: false);
    if (record.Phase != UpdateAttemptPhase.Downloading ||
        record.LauncherPid != Process.GetCurrentProcess().Id)
        throw new InvalidOperationException(
            $"Expected a fresh attempt owned by this probe, got phase {record.Phase} pid {record.LauncherPid}.");
    File.WriteAllText(args[3], $"{record.AttemptId:D}|{record.LauncherPid}");
    Thread.Sleep(Timeout.Infinite);
}

if (args.Length == 3 && args[0] == "attempt-begin-exit")
{
    // Cross-process single-flight scenario B: this probe creates an attempt it owns and
    // exits immediately, leaving a dead-owner Downloading record for takeover.
    var record = new DurableUpdateAttemptStore(args[1]).TryBeginDownloadingAttempt(
        UpdateStateDirectory.ForInstall(args[1], args[2]), "2.0.0", isForcibly: false);
    Console.WriteLine($"{record.AttemptId:D}|{record.LauncherPid}");
    return;
}

if (args.Length == 5 && args[0] == "snapshot-create")
{
    var installPath = args[1];
    var attemptId = Guid.Parse(args[2]);
    var sourcePath = args[3];
    var snapshotPath = args[4];
    var store = new DurableUpdateAttemptStore(installPath);
    store.Begin(attemptId);
    store.ReserveSnapshot(attemptId, snapshotPath);
    StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
        rejectReparsePoints: true);
    store.BindSnapshot(attemptId, snapshotPath);
    Console.WriteLine(store.GetAttempt(attemptId).SnapshotManifestHash);
    return;
}

if (args.Length == 5 && args[0] == "snapshot-verify")
{
    try
    {
        new DurableUpdateAttemptStore(args[1])
            .VerifySnapshotContent(Guid.Parse(args[2]), args[3], args[4]);
        Console.WriteLine("verified");
    }
    catch (InvalidDataException)
    {
        Console.WriteLine("rejected");
    }
    return;
}

if (args.Length == 4 && args[0] == "attempt-claim")
{
    try
    {
        var claim = new DurableUpdateAttemptStore(args[1]).ClaimRecovery(Guid.Parse(args[2]), long.Parse(args[3]));
        Console.WriteLine($"claimed|{claim.Fence}|{claim.ClaimId}");
    }
    catch (InvalidOperationException)
    {
        Console.WriteLine("stale");
    }
    return;
}

if (args.Length == 5 && args[0] == "attempt-bind-hold")
{
    var installPath = args[1];
    var attemptId = Guid.Parse(args[2]);
    var sourcePath = args[3];
    var readyPath = args[4];
    var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory,
        StorageManager.GetBackupDirectoryName() + "-" + attemptId.ToString("N"));
    var store = new DurableUpdateAttemptStore(installPath);
    store.Begin(attemptId);
    store.ReserveSnapshot(attemptId, snapshotPath);
    StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true);
    store.BindSnapshot(attemptId, snapshotPath);
    File.WriteAllText(readyPath, "bound");
    Thread.Sleep(Timeout.Infinite);
    return;
}

if (args.Length == 3 && args[0] == "native-handoff")
{
    var handoff = new StartupHealthHandoff(args[1]);
    var nativeId = Guid.NewGuid();
    handoff.Prepare(nativeId, DateTimeOffset.UtcNow.AddMinutes(1));
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    start.ArgumentList.Add("business-ready");
    start.ArgumentList.Add(args[2]);
    using var child = handoff.Start(nativeId, start);
    if (await handoff.WaitAsync(nativeId, child) != StartupHealthStatus.Healthy)
        throw new InvalidOperationException("Native handoff failed.");
    Console.WriteLine("healthy");
    return;
}

if (args.Length == 4 && args[0] == "handoff-prepare")
{
    new StartupHealthHandoff(args[1]).Prepare(Guid.Parse(args[2]), DateTimeOffset.UtcNow.AddSeconds(30));
    File.WriteAllText(args[3], "prepared");
    Thread.Sleep(Timeout.Infinite);
    return;
}

if (args.Length == 7 && args[0] == "handoff-host")
{
    var handoff = new StartupHealthHandoff(args[1]);
    var handoffId = Guid.Parse(args[2]);
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    start.ArgumentList.Add("exec");
    start.ArgumentList.Add("--runtimeconfig");
    start.ArgumentList.Add(args[5]);
    start.ArgumentList.Add("--depsfile");
    start.ArgumentList.Add(args[6]);
    start.ArgumentList.Add(args[4]);
    start.ArgumentList.Add("wait");
    using var child = handoff.Start(handoffId, start);
    File.WriteAllText(args[3], child.Id.ToString());
    await handoff.WaitAsync(handoffId, child);
    return;
}

if (args.Length == 1 && args[0] == "disabled")
{
    if (StartupHealthProcess.ConfirmCurrentProcess())
        throw new InvalidOperationException("Monitoring was unexpectedly enabled.");
    return;
}

if (args.Length == 7 && args[0] == "host")
{
    var host = new StartupHealthProcess(args[1]);
    var attempt = Guid.Parse(args[2]);
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    start.ArgumentList.Add("exec");
    start.ArgumentList.Add("--runtimeconfig");
    start.ArgumentList.Add(args[5]);
    start.ArgumentList.Add("--depsfile");
    start.ArgumentList.Add(args[6]);
    start.ArgumentList.Add(args[4]);
    start.ArgumentList.Add("wait");
    using var child = host.Start(attempt, start);
    File.WriteAllText(args[3], child.Id.ToString());
    await host.WaitAsync(attempt, child);
    return;
}

if (args.Length == 2 && args[0] == "business-ready")
{
    if (!File.Exists(args[1]) || File.ReadAllText(args[1]) != "ready")
    {
        Console.Error.WriteLine("The business readiness check failed.");
        Environment.ExitCode = 1;
        return;
    }
    if (!StartupHealthProcess.ConfirmCurrentProcess())
        throw new InvalidOperationException("Readiness confirmation was not recorded.");
    return;
}

if (args.Length == 1 && args[0] == "exit")
    return;

if (args.Length == 1 && args[0] == "wait")
{
    Thread.Sleep(Timeout.Infinite);
    return;
}

var root = args[0];
if (args.Length == 2 && args[1] == "roundtrip")
{
    var store = new StartupHealthStore(root);
    var attempt = store.Begin(DateTimeOffset.UtcNow.AddMinutes(1));
    Environment.SetEnvironmentVariable(StartupHealthProcess.DirectoryVariable, root);
    Environment.SetEnvironmentVariable(StartupHealthProcess.AttemptVariable, attempt.ToString("D"));
    if (!StartupHealthProcess.ConfirmCurrentProcess() || new StartupHealthStore(root).GetStatus(attempt) != StartupHealthStatus.Healthy)
        throw new InvalidOperationException("Startup health roundtrip failed.");
    Console.WriteLine("healthy");
    return;
}

var id = Guid.Parse(args[1]);
if (args[2] == "status")
{
    Console.WriteLine(new StartupHealthStore(root).GetStatus(id));
}
else if (args[2] == "hold-lock")
{
    using var held = new FileStream(Path.Combine(root, id.ToString("N"), "lock"),
        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    File.WriteAllText(args[3], "ready");
    Thread.Sleep(Timeout.Infinite);
}
else
{
    var store = new StartupHealthStore(root);
    var changed = args[2] == "healthy"
        ? store.ConfirmHealthy(id)
        : store.ReportFailure(id, StartupHealthStatus.Failed);
    Console.WriteLine(changed ? "changed" : "unchanged");
}

/// <summary>Startup self-check that always reports the new version as unhealthy.</summary>
internal sealed class FailingSelfCheckHooks : IStartupHealthHooks
{
    public Task<bool> OnStartupSelfCheckAsync(HookContext ctx) => Task.FromResult(false);
}
