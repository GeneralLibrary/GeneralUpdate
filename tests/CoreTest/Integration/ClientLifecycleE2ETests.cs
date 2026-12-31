using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using CoreTest.Shared;
using CoreTest.TestServers;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Ipc;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.StartupHealth;

namespace CoreTest.Integration;

/// <summary>
///     Fully automated client-lifecycle E2E: a real Client process (the multi-role probe)
///     talks to a real loopback update server, stages the update through the encrypted
///     IPC contract, a real updater process applies it, and the new version confirms
///     (or fails) its startup health — all over real processes, real files and the
///     attempt journal. No external services.
///
///     Installation layout per test:
///       install/
///         App.exe                        (probe apphost copy — the "main application")
///         StartupHealthProbe.dll + deps  (the apphost's embedded entry point)
///         app-state.txt                  (old-version marker, rollback target)
///         generalupdate.manifest.json    (identity: version 1.0.0, updater in ./updater)
///         updater/StartupHealthProbe.exe (+ runtime)   — the "updater executable"
/// </summary>
[Collection("NonParallel_EventManager")]
public sealed class ClientLifecycleE2ETests : IDisposable
{
    private const int PackageRecordId = 123;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "client-lifecycle-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _receivedReports = new();

    private string InstallPath => Path.Combine(_root, "install");
    private string SignalPath(string name) => Path.Combine(_root, name);

    // ────────────────────────── environment helpers ──────────────────────────

    /// <summary>Builds the installation tree, the update server and the package payload.</summary>
    private (LocalHttpServer Server, string PackagePath, string PackageHash) SetupEnvironment(string name,
        string serverVersion = "2.0.0")
    {
        var installPath = InstallPath;
        Directory.CreateDirectory(installPath);

        // The "main application" is a probe apphost copy at the installation root; the
        // updater is a second copy in its own subdirectory (manifest updatePath). The
        // updater subdirectory is excluded from snapshots (probe Directories), so a
        // rollback never touches the files the running updater has locked.
        UpdaterDeployment.Deploy(installPath, "App.exe");
        UpdaterDeployment.Deploy(Path.Combine(installPath, "updater"), "Update.exe");
        File.WriteAllText(Path.Combine(installPath, "app-state.txt"), "before-update");

        File.WriteAllText(Path.Combine(installPath, "generalupdate.manifest.json"), JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["mainAppName"] = "App.exe",
            ["clientVersion"] = "1.0.0",
            ["updateAppName"] = "Update.exe",
            ["updatePath"] = "updater"
        }));

        var packagePath = Path.Combine(_root, $"{name}.zip");
        ArchiveBuilder.CreateZip(packagePath, ("added.txt", "installed-by-updater"));
        var packageHash = ArchiveBuilder.Sha256(packagePath);
        var packageBytes = File.ReadAllBytes(packagePath);

        var server = new LocalHttpServer();
        server.Start();
        var versionJson = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["code"] = 200,
            ["body"] = new[]
            {
                new Dictionary<string, object>
                {
                    ["recordId"] = PackageRecordId,
                    ["name"] = Path.GetFileName(packagePath),
                    ["version"] = serverVersion,
                    ["hash"] = packageHash,
                    ["url"] = server.BaseUrl + Path.GetFileName(packagePath),
                    ["size"] = packageBytes.Length,
                    ["appType"] = (int)AppType.Client,
                    ["packageType"] = (int)PackageType.Full,
                    ["format"] = "zip"
                }
            }
        });
        _serverUrl = server.BaseUrl;
        var encodedName = Uri.EscapeDataString(Path.GetFileName(packagePath));
        server.Responder = request =>
        {
            if (request.Method == "POST" && request.RawUrl.Contains("update", StringComparison.OrdinalIgnoreCase))
                return ScriptedResponse.Json(200, versionJson);
            if (request.Method == "GET" && request.RawUrl.Contains(encodedName, StringComparison.OrdinalIgnoreCase))
                return ScriptedResponse.Bytes(packageBytes, "application/octet-stream");
            if (request.Method == "POST" && request.RawUrl.Contains("report", StringComparison.OrdinalIgnoreCase))
            {
                _receivedReports.Enqueue(request.BodyText);
                return ScriptedResponse.Json("{\"code\":200,\"body\":true}");
            }
            return ScriptedResponse.Json(404, "{}");
        };
        return (server, packagePath, packageHash);
    }

    /// <summary>Builds a probe for the client-launch role against the given server.</summary>
    private ProcessStartInfo ClientProbeStart(string url, string installPath, string signalPath, string mode)
    {
        // No TEMP override: the IPC directory is already scoped per installation, and
        // keeping the inherited TEMP means sender and receiver resolve identical paths.
        return CreateProbeStart("client-launch", url, installPath, signalPath, mode);
    }

    /// <summary>
    ///     Launches the updater exactly the way the framework does: the apphost in the
    ///     installation root, no command-line arguments, its role supplied through the
    ///     environment. Its BaseDirectory IS the installation path, so both the IPC
    ///     contract and the journal resolve through the install-scoped discovery.
    /// </summary>
    private static ProcessStartInfo UpdaterProbeStart(string installPath, bool crashNewVersion = false)
    {
        var start = new ProcessStartInfo(Path.Combine(installPath, "updater", "Update.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.EnvironmentVariables["GU_PROBE_ROLE"] = "attempt-apply";
        if (crashNewVersion)
        {
            // The guardian's "new version" inherits this and exits with a non-zero code
            // immediately; the guardian then rolls the attempt back.
            start.EnvironmentVariables["GU_APP_ROLE"] = "crash";
        }
        return start;
    }

    private static ProcessStartInfo CreateProbeStart(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "CoreTest.runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "CoreTest.deps.json"));
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "StartupHealthProbe.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        return start;
    }

    private static Process StartProbe(ProcessStartInfo start)
        => Process.Start(start) ?? throw new InvalidOperationException("Failed to start the lifecycle probe.");

    /// <summary>Waits for a process to exit within the deadline; returns false on timeout.</summary>
    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>Runs a probe to completion, failing on a non-zero exit or stderr output.</summary>
    private static async Task<string> RunProbeAsync(ProcessStartInfo start, TimeSpan? timeout = null)
    {
        using var process = StartProbe(start);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout ?? TimeSpan.FromSeconds(90));
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        var error = await stderr;
        Assert.True(process.ExitCode == 0,
            $"The probe exited with {process.ExitCode}. stderr: {error}\nstdout: {await stdout}");
        return await stdout;
    }

    private static async Task<string> WaitForSignalAsync(string signalPath, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(90));
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(signalPath)) return File.ReadAllText(signalPath);
            await Task.Delay(200);
        }
        throw new TimeoutException($"The signal file {signalPath} never appeared.");
    }

    /// <summary>Polls the journal until the active attempt reaches the expected phase.</summary>
    private static DurableUpdateAttemptRecord WaitForPhase(string installPath, UpdateAttemptPhase expected,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(60));
        while (DateTime.UtcNow < deadline)
        {
            var record = new DurableUpdateAttemptStore(installPath).FindActiveAttempt();
            if (record != null && record.Phase >= expected) return record;
            Thread.Sleep(300);
        }
        throw new TimeoutException($"No attempt reached phase {expected} within the deadline.");
    }

    private static string ReadManifestVersion(string installPath)
    {
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(installPath, "generalupdate.manifest.json")));
        return manifest.RootElement.GetProperty("clientVersion").GetString() ?? string.Empty;
    }

    /// <summary>One-line journal state for failure diagnostics (phase/status of the active attempt).</summary>
    private static string DescribeJournalState(string installPath)
    {
        try
        {
            var record = new DurableUpdateAttemptStore(installPath).FindActiveAttempt();
            return record == null
                ? "no active attempt"
                : $"phase={record.Phase}, status={record.Status}, attempt={record.AttemptId:N}";
        }
        catch (Exception ex)
        {
            return $"journal unreadable: {ex.Message}";
        }
    }

    // ────────────────────────── scenarios ──────────────────────────

    [Fact]
    public async Task Full_cycle_client_stages_updater_applies_new_version_confirms()
    {
        var installPath = InstallPath;
        var (server, _, _) = SetupEnvironment("happy");
        try
        {
            var requestUrl = server.BaseUrl + "update";

            // 1) The client stages the update and publishes the contract. The hold mode
            //    parks the probe after staging: a graceful exit would fire the exit-time
            //    install hook, claim the attempt and launch an updater that consumes the
            //    contract — racing the updater this scenario launches itself. The kill
            //    leaves the attempt Ready with the launcher gone, exactly the state a
            //    dead launcher hands to a fresh updater.
            var stagedSignal = SignalPath("staged.signal");
            using (var client = StartProbe(ClientProbeStart(requestUrl, installPath, stagedSignal, "ready-hold")))
            {
                var signal = await WaitForSignalAsync(stagedSignal);
                Assert.Equal("launched", signal);
                if (!client.HasExited) client.Kill(entireProcessTree: true);
            }

            var record = WaitForPhase(installPath, UpdateAttemptPhase.Ready);
            Assert.Equal("2.0.0", record.TargetVersion);
            Assert.True(File.Exists(Path.Combine(record.PackageDirectory!, "happy.zip")),
                "The package must be staged inside the attempt directory.");
            Assert.True(File.Exists(Path.Combine(IpcScope.ForInstall(installPath), "process_info.enc")),
                "The contract must exist while the attempt is Ready.");

            // The updater never launches against an unclaimed Ready attempt (MarkVerifying
            // requires Installing), so claim the install the way the client's install
            // decision would have — launcher pid 0 because the launcher is already dead.
            Assert.True(new DurableUpdateAttemptStore(installPath).ClaimInstalling(record.AttemptId, launcherPid: 0),
                "The Ready attempt must accept the install claim.");

            // 2) The updater applies the staged packages, launches the new version as its
            //    guardian and commits when the new version exits cleanly.
            var updaterOutput = await RunProbeAsync(UpdaterProbeStart(installPath), TimeSpan.FromSeconds(120));
            var addedPath = Path.Combine(installPath, "added.txt");
            Assert.True(File.Exists(addedPath),
                $"The updater did not install 'added.txt' (journal: {DescribeJournalState(installPath)}).\n" +
                $"Updater stdout:\n{updaterOutput}");
            Assert.Equal("installed-by-updater", File.ReadAllText(addedPath));
            Assert.Equal("2.0.0", ReadManifestVersion(installPath));

            Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
            Assert.False(Directory.Exists(record.SnapshotPath), "The snapshot must be cleaned after commit.");
            Assert.False(Directory.Exists(record.PackageDirectory), "The staged packages must be cleaned after commit.");

            // The success report for the package record reaches the server.
            var successReport = await AwaitReportAsync(body => body.Contains($"\"recordId\":{PackageRecordId}")
                                                              && body.Contains("\"status\":2"));
            Assert.NotNull(successReport);
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task Install_now_decision_launches_the_updater_from_the_client()
    {
        var installPath = InstallPath;
        var (server, _, _) = SetupEnvironment("installnow");
        try
        {
            var stagedSignal = SignalPath("installnow.signal");
            // The client process itself launches the updater (UpdateReady.InstallNow) and
            // stays alive briefly so the child can inherit its environment and finish.
            using (var client = StartProbe(ClientProbeStart(server.BaseUrl + "update", installPath, stagedSignal, "installnow")))
            {
                await WaitForSignalAsync(stagedSignal);
                WaitForPhase(installPath, UpdateAttemptPhase.Installing, TimeSpan.FromSeconds(90));
                // Do NOT kill the client process tree: the updater it launched is a child
                // and must finish applying. It exits by itself after the graceful-shutdown
                // window; wait for the journal to reach its terminal state instead.
            }

            var commitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
            while (DateTime.UtcNow < commitDeadline && new DurableUpdateAttemptStore(installPath).FindActiveAttempt() != null)
                Thread.Sleep(300);

            // The client-launched updater runs to the committed terminal state on its own.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
            while (DateTime.UtcNow < deadline && new DurableUpdateAttemptStore(installPath).FindActiveAttempt() != null)
                Thread.Sleep(300);
            Assert.Equal("installed-by-updater", File.ReadAllText(Path.Combine(installPath, "added.txt")));
            Assert.Equal("2.0.0", ReadManifestVersion(installPath));
            Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task Exit_hook_installs_when_the_client_process_exits()
    {
        var installPath = InstallPath;
        var (server, _, _) = SetupEnvironment("exitinstall");
        try
        {
            var stagedSignal = SignalPath("exitinstall.signal");
            // Default mode arms the exit-time install: the probe simply exits and the
            // ProcessExit hook claims the attempt and launches the updater.
            using (var client = StartProbe(ClientProbeStart(server.BaseUrl + "update", installPath, stagedSignal, "ready")))
            {
                await WaitForSignalAsync(stagedSignal);
                var exited = await WaitForExitAsync(client, TimeSpan.FromSeconds(30));
                if (!exited && !client.HasExited) client.Kill(entireProcessTree: true);
            }

            WaitForPhase(installPath, UpdateAttemptPhase.Installing, TimeSpan.FromSeconds(90));
            var commitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
            while (DateTime.UtcNow < commitDeadline && new DurableUpdateAttemptStore(installPath).FindActiveAttempt() != null)
                Thread.Sleep(300);
            Assert.Equal("installed-by-updater", File.ReadAllText(Path.Combine(installPath, "added.txt")));
            Assert.Equal("2.0.0", ReadManifestVersion(installPath));
            Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task Failed_selfcheck_rolls_back_through_the_updater_and_marks_the_bad_version()
    {
        var installPath = InstallPath;
        var (server, _, _) = SetupEnvironment("selfcheck");
        try
        {
            var requestUrl = server.BaseUrl + "update";

            // Stage + apply, exactly like the happy path. The hold mode keeps the probe
            // alive after staging so the exit-time install hook cannot claim the attempt
            // or launch a competing updater; the kill leaves it Ready for this scenario's
            // own updater. The selfcheck-fail mode seeds GU_APP_ROLE=wait, which the
            // guardian's new version inherits and hangs on (the verification deadline
            // then rolls everything back).
            var stagedSignal = SignalPath("selfcheck-stage.signal");
            using (var client = StartProbe(ClientProbeStart(requestUrl, installPath, stagedSignal, "selfcheck-fail-hold")))
            {
                await WaitForSignalAsync(stagedSignal);
                if (!client.HasExited) client.Kill(entireProcessTree: true);
            }
            var record = WaitForPhase(installPath, UpdateAttemptPhase.Ready);
            Assert.True(new DurableUpdateAttemptStore(installPath).ClaimInstalling(record.AttemptId, launcherPid: 0),
                "The Ready attempt must accept the install claim.");
            var snapshotPath = record.SnapshotPath!;
            // Republish the contract in guardian mode with a 2s verification window. The
            // client seeded GU_APP_ROLE=wait, so the guardian's "new version" hangs, the
            // deadline fires, RollBackAsync stops it and restores the pre-update snapshot.
            // TempPath points at the real attempt package directory: that is where the
            // staged zip lives.
            SendContract(installPath, snapshotPath: snapshotPath,
                tempPath: record.PackageDirectory!,
                packageName: "selfcheck.zip", launchClientAfterUpdate: true,
                healthTimeout: TimeSpan.FromSeconds(2));
            await RunProbeAsync(UpdaterProbeStart(installPath, crashNewVersion: true), TimeSpan.FromSeconds(90));

            // Wait for the rolled-back terminal state. The terminal-state cleanup deletes
            // the journal record itself, so completion is observed through the active
            // attempt disappearing and the installation being restored.
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                if (new DurableUpdateAttemptStore(installPath).FindActiveAttempt() == null
                    && !File.Exists(Path.Combine(installPath, "added.txt")))
                    break;
                Thread.Sleep(300);
            }

            Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());

            // The installation is exactly the pre-update state again.
            Assert.False(File.Exists(Path.Combine(installPath, "added.txt")),
                "The rollback must remove files the new version introduced.");
            Assert.Equal("before-update", File.ReadAllText(Path.Combine(installPath, "app-state.txt")));
            Assert.Equal("1.0.0", ReadManifestVersion(installPath));
            Assert.False(Directory.Exists(snapshotPath), "The snapshot must be cleaned after a rollback.");

            // The failed version marker blocks the next attempt at this version.
            Assert.Equal("2.0.0", Environments.GetEnvironmentVariable("UpgradeFail", installPath));

            // The failure report reaches the server.
            var failureReport = await AwaitReportAsync(body => body.Contains($"\"recordId\":{PackageRecordId}")
                                                               && body.Contains("\"status\":3"));
            Assert.NotNull(failureReport);
        }
        finally
        {
            KillDeployedProcesses();
            server.Dispose();
        }
    }

    [Fact]
    public async Task Same_version_reports_no_update_and_never_stages()
    {
        var installPath = InstallPath;
        // The server answers with the version the client already has.
        var (server, _, _) = SetupEnvironment("same-version", serverVersion: "1.0.0");
        try
        {
            var signal = SignalPath("same-version.signal");
            using (var client = StartProbe(ClientProbeStart(server.BaseUrl + "update", installPath, signal, "ready")))
            {
                Assert.Equal("launched", await WaitForSignalAsync(signal));
                var exited = await WaitForExitAsync(client, TimeSpan.FromSeconds(30));
                if (!exited && !client.HasExited) client.Kill(entireProcessTree: true);
            }

            Assert.Null(new DurableUpdateAttemptStore(installPath).FindActiveAttempt());
            Assert.False(File.Exists(Path.Combine(IpcScope.ForInstall(installPath), "process_info.enc")),
                "No contract may be published for a no-op cycle.");
            Assert.Empty(_receivedReports);
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task Expired_verification_deadline_is_rolled_back_by_a_relaunched_updater()
    {
        var installPath = InstallPath;
        var (server, _, packagePath) = SetupEnvironment("expired");
        try
        {
            var requestUrl = server.BaseUrl + "update";

            // Stage through the real client flow first. The hold mode parks the probe so
            // the exit-time install hook cannot claim the attempt or launch an updater
            // that would race the rollback this scenario drives; the kill leaves it Ready.
            var stagedSignal = SignalPath("expired-stage.signal");
            using (var client = StartProbe(ClientProbeStart(requestUrl, installPath, stagedSignal, "ready-hold")))
            {
                await WaitForSignalAsync(stagedSignal);
                if (!client.HasExited) client.Kill(entireProcessTree: true);
            }
            var record = WaitForPhase(installPath, UpdateAttemptPhase.Ready);

            // Shrink the verification window to something already elapsed, so the next
            // client startup sees an expired deadline and hands the rollback to the updater.
            var journal = new DurableUpdateAttemptStore(installPath);
            Assert.True(journal.ClaimInstalling(record.AttemptId, launcherPid: 0),
                "The Ready attempt must accept the install claim.");
            journal.MarkVerifying(record.AttemptId, TimeSpan.FromMilliseconds(1), null, PackageRecordId, 1);
            await Task.Delay(TimeSpan.FromSeconds(2));

            var signal = SignalPath("expired-new.signal");
            using (var newVersion = StartProbe(ClientProbeStart(requestUrl, installPath, signal, "ready")))
            {
                // The recovery path launches the updater and requests this process to exit;
                // wait for it to leave, then wait for the updater to finish the rollback.
                var exited = await WaitForExitAsync(newVersion, TimeSpan.FromSeconds(60));
                if (!exited && !newVersion.HasExited) newVersion.Kill(entireProcessTree: true);
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                if (journal.FindActiveAttempt() == null
                    && !File.Exists(Path.Combine(installPath, "added.txt")))
                    break;
                Thread.Sleep(300);
            }

            Assert.Null(journal.FindActiveAttempt());
            Assert.False(File.Exists(Path.Combine(installPath, "added.txt")));
            Assert.Equal("1.0.0", ReadManifestVersion(installPath));
        }
        finally
        {
            server.Dispose();
        }
    }

    /// <summary>
    ///     Publishes a contract the test fully controls (unlike the probe's own contract,
    ///     whose option wiring is not under test here). Mirrors the client's mapper usage.
    /// </summary>
    private void SendContract(string installPath, string snapshotPath, string tempPath,
        string packageName, bool launchClientAfterUpdate, TimeSpan? healthTimeout = null)
    {
        var contract = ConfigurationMapper.MapToProcessContract(new UpdateContext
        {
            MainAppName = "App.exe",
            UpdateAppName = "Update.exe",
            InstallPath = installPath,
            ClientVersion = "1.0.0",
            LastVersion = "2.0.0",
            AppSecretKey = "test-key",
            BackupDirectory = snapshotPath,
            TempPath = tempPath,
            Encoding = System.Text.Encoding.UTF8,
            Format = Format.Zip,
            PatchEnabled = false,
            LaunchClientAfterUpdate = launchClientAfterUpdate,
            StartupHealthTimeout = healthTimeout ?? TimeSpan.FromSeconds(120),
            ReportUrl = _serverUrl + "report"
        }, new List<VersionEntry>
        {
            new()
            {
                RecordId = PackageRecordId,
                Name = packageName,
                Version = "2.0.0",
                Hash = ArchiveBuilder.Sha256(Path.Combine(tempPath, packageName)),
                AppType = (int)AppType.Client,
                PackageType = (int)PackageType.Full,
                Format = "Zip"
            }
        }, BlackDefaults.DefaultFormats, BlackDefaults.DefaultFiles, BlackDefaults.DefaultDirectories);
        new EncryptedFileProcessContractProvider(IpcScope.ForInstall(installPath)).Send(contract);
    }

    private string? _serverUrl;

    /// <summary>
    ///     Kills probe processes (App.exe/Update.exe) that the tests deployed under the
    ///     temp root and that may outlive the scenario (e.g. the restored old version in
    ///     the hang role). Processes outside the temp root are never touched.
    /// </summary>
    private static void KillDeployedProcesses()
    {
        // Linux process names keep the deployed file's extension ("App.exe"), while
        // Windows GetProcessesByName matches the stem — cover both shapes.
        var names = OperatingSystem.IsWindows()
            ? new[] { "App", "Update", "StartupHealthProbe" }
            : new[] { "App.exe", "Update.exe", "StartupHealthProbe", "App", "Update" };
        foreach (var name in names)
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = process.MainModule?.FileName;
                    if (path != null && path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                        process.Kill(entireProcessTree: true);
                }
                catch { /* already gone or access denied */ }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    /// <summary>Waits until a report body matching the predicate arrives (or times out).</summary>
    private async Task<string?> AwaitReportAsync(Func<string, bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < deadline)
        {
            foreach (var body in _receivedReports)
                if (predicate(body)) return body;
            await Task.Delay(200);
        }
        return null;
    }

    public void Dispose()
    {
        if (Environment.GetEnvironmentVariable("GU_E2E_KEEP") == null) { try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ } }
        EventManager.Instance.Clear();
    }
}
