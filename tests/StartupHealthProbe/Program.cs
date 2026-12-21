using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download.Reporting;
using System.Diagnostics;

if (args.Length == 0)
{
    // Launched bare (e.g. as a rollback stub by the scheduler tests, which only needs
    // Process.Start to succeed): do nothing and exit cleanly.
    return;
}

if (args.Length == 1 && args[0] == "attempt-apply")
{
    // Full updater flow: contract is read inside LaunchAsync for the Upgrade role;
    // the journal decides between apply, verification guard and rollback.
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
