using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Download.Abstractions;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.Download.Reporting;
using GeneralUpdate.Core.Event;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.Ipc;
using GeneralUpdate.Core.StartupHealth;
using GeneralUpdate.Core.Strategy;
using Moq;
using Microsoft.Data.Sqlite;

namespace CoreTest.StartupHealth;

[Collection("NonParallel_EventManager")]
public sealed class DurableUpdateAttemptStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "durable-update-attempt-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Attempt_phases_round_trip_through_the_journal()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(installPath);
        var store = new DurableUpdateAttemptStore(installPath);

        var attemptId = store.BeginAttempt();
        Assert.Equal(UpdateAttemptPhase.NotStarted, store.GetAttempt(attemptId).Phase);

        var packageDirectory = Path.Combine(installPath, "packages", attemptId.ToString("N"));
        Directory.CreateDirectory(packageDirectory);
        store.MarkDownloading(attemptId, "2.0.0", packageDirectory, isForcibly: true);
        var downloading = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Downloading, downloading.Phase);
        Assert.Equal("2.0.0", downloading.TargetVersion);
        Assert.Equal(packageDirectory, downloading.PackageDirectory);
        Assert.True(downloading.IsForcibly);

        var snapshotPath = BindSnapshot(installPath, store, attemptId);
        store.MarkReady(attemptId);
        Assert.Equal(UpdateAttemptPhase.Ready, store.GetAttempt(attemptId).Phase);

        Assert.True(store.ClaimInstalling(attemptId, launcherPid: 4242));
        var installing = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Installing, installing.Phase);
        Assert.Equal(4242, installing.LauncherPid);

        store.MarkVerifying(attemptId, TimeSpan.FromSeconds(120), null);
        var verifying = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Verifying, verifying.Phase);
        Assert.True(verifying.VerificationDeadline > DateTime.UtcNow.AddSeconds(100));

        Assert.True(store.MarkCommitted(attemptId));
        Assert.Equal(UpdateAttemptPhase.Committed, store.GetAttempt(attemptId).Phase);
        Assert.Equal(DurableUpdateAttemptStatus.HealthyConfirmed, store.GetAttempt(attemptId).Status);
        Assert.False(store.MarkCommitted(attemptId));
    }

    [Fact]
    public void Ready_to_installing_claim_is_single_flight()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(installPath);
        var attemptId = Guid.NewGuid();
        var store = CreateReadyAttempt(installPath, out attemptId);

        Assert.True(store.ClaimInstalling(attemptId, launcherPid: 1));
        Assert.False(store.ClaimInstalling(attemptId, launcherPid: 2));
        Assert.Equal(1, store.GetAttempt(attemptId).LauncherPid);
    }

    [Fact]
    public void Verifying_attempt_rolls_back_under_its_recovery_claim()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(installPath);
        var attemptId = Guid.NewGuid();
        var store = CreateVerifyingAttempt(installPath, out attemptId);
        Assert.Equal(UpdateAttemptPhase.Verifying, store.GetAttempt(attemptId).Phase);

        var claim = store.ClaimRecovery(attemptId, expectedFence: 0);
        store.MarkRolledBack(attemptId, claim);
        var record = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.RolledBack, record.Phase);
        Assert.Equal(DurableUpdateAttemptStatus.RecoveryCompleted, record.Status);
    }

    [Fact]
    public void Marked_failed_attempts_keep_their_snapshot_for_manual_recovery()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(installPath);
        var attemptId = Guid.NewGuid();
        var store = CreateInstallingAttempt(installPath, out attemptId);

        store.MarkFailed(attemptId);
        var record = store.GetAttempt(attemptId);
        Assert.Equal(UpdateAttemptPhase.Failed, record.Phase);
        Assert.Equal(DurableUpdateAttemptStatus.SnapshotBound, record.Status);
        Assert.True(Directory.Exists(record.SnapshotPath));
    }

    [Fact]
    public void FindActiveAttempt_returns_the_only_active_record()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(installPath);
        var attemptId = Guid.NewGuid();
        var store = CreateVerifyingAttempt(installPath, out attemptId);

        var active = store.FindActiveAttempt();
        Assert.NotNull(active);
        Assert.Equal(attemptId, active.AttemptId);
        Assert.Equal(UpdateAttemptPhase.Verifying, active.Phase);

        store.MarkCommitted(attemptId);
        Assert.Null(store.FindActiveAttempt());
    }

    [Fact]
    public void CleanupAttemptArtifacts_removes_snapshot_packages_and_manifests()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(installPath);
        var attemptId = Guid.NewGuid();
        var store = CreateVerifyingAttempt(installPath, out attemptId);

        var record = store.GetAttempt(attemptId);
        store.CleanupAttemptArtifacts(record);

        Assert.False(Directory.Exists(record.SnapshotPath));
        Assert.False(Directory.Exists(record.PackageDirectory));
        Assert.False(File.Exists(DurableUpdateSnapshotManifest.ManifestPath(installPath, attemptId)));
        Assert.False(File.Exists(PostInstallPathsManifest.PathFor(installPath, attemptId)));
    }

    [Fact]
    public void Legacy_backup_cleanup_does_not_create_attempt_journal_metadata()
    {
        var installPath = Path.Combine(_root, "install");
        Directory.CreateDirectory(Path.Combine(installPath, StorageManager.BackupRootDirectory));

        StorageManager.CleanBackup(installPath);

        Assert.False(Directory.Exists(DurableUpdateAttemptStore.GetDirectory(installPath)));
    }

    [Fact]
    public void Real_backup_is_bound_to_its_reserved_path_and_retention_keeps_the_pin()
    {
        var installPath = Path.Combine(_root, "install");
        var sourcePath = Path.Combine(_root, "source");
        Directory.CreateDirectory(installPath);
        Directory.CreateDirectory(sourcePath);
        File.WriteAllText(Path.Combine(sourcePath, "state.txt"), "snapshot");
        var attemptId = Guid.NewGuid();
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory,
            "backup-old-" + attemptId.ToString("N"));
        var store = new DurableUpdateAttemptStore(installPath);
        store.Begin(attemptId);
        store.ReserveSnapshot(attemptId, snapshotPath);
        StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
            rejectReparsePoints: true);
        store.BindSnapshot(attemptId, snapshotPath);

        for (var index = 0; index < 3; index++)
        {
            var other = Path.Combine(installPath, StorageManager.BackupRootDirectory, $"backup-new-{index}");
            Directory.CreateDirectory(other);
        }

        StorageManager.CleanBackup(installPath, keepVersions: 1);

        Assert.Equal(DurableUpdateAttemptStatus.SnapshotBound, store.GetAttempt(attemptId).Status);
        Assert.Equal(Path.GetFullPath(snapshotPath), Path.GetFullPath(store.GetAttempt(attemptId).SnapshotPath!));
        Assert.Equal("snapshot", File.ReadAllText(Path.Combine(snapshotPath, "state.txt")));
        Assert.DoesNotContain(DurableUpdateAttemptStore.GetDirectory(installPath), StorageManager.GetLatestBackup(installPath));
    }

    [Fact]
    public void Attempt_specific_backup_never_deletes_an_existing_destination()
    {
        var sourcePath = CreateSource();
        var snapshotPath = Path.Combine(_root, ".backups", "backup-unique-attempt");
        Directory.CreateDirectory(snapshotPath);
        File.WriteAllText(Path.Combine(sourcePath, "file.txt"), "new");
        File.WriteAllText(Path.Combine(snapshotPath, "file.txt"), "existing");

        Assert.Throws<IOException>(() =>
            StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true));

        Assert.Equal("existing", File.ReadAllText(Path.Combine(snapshotPath, "file.txt")));
    }

    [Fact]
    public void Strict_backup_and_bound_snapshot_reject_directory_links()
    {
        var installPath = Path.Combine(_root, "link-install");
        var sourcePath = Path.Combine(_root, "link-source");
        var externalPath = Path.Combine(_root, "outside");
        Directory.CreateDirectory(installPath);
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(externalPath);
        File.WriteAllText(Path.Combine(externalPath, "outside.txt"), "outside");
        var link = Path.Combine(sourcePath, "linked");
        CreateDirectoryLink(link, externalPath);
        try
        {
            var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory, "backup-link");
            Assert.Throws<InvalidDataException>(() =>
                StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
                    rejectReparsePoints: true));
            Assert.False(Directory.Exists(snapshotPath));
        }
        finally
        {
            Directory.Delete(link);
        }

        File.WriteAllText(Path.Combine(sourcePath, "data.txt"), "data");
        var store = CreateBoundAttempt(installPath, sourcePath, out var attemptId);
        var record = store.GetAttempt(attemptId);
        var snapshotLink = Path.Combine(record.SnapshotPath!, "linked");
        CreateDirectoryLink(snapshotLink, externalPath);
        try
        {
            Assert.Throws<InvalidDataException>(() =>
                store.VerifySnapshotContent(attemptId, record.SnapshotPath!, record.SnapshotManifestHash!));
        }
        finally
        {
            Directory.Delete(snapshotLink);
        }
    }

    [Fact]
    public void Legacy_update_strategy_keeps_its_success_report()
    {
        var reports = new List<UpdateReport>();
        var reporter = new Mock<IUpdateReporter>();
        reporter.Setup(r => r.ReportAsync(It.IsAny<UpdateReport>(), It.IsAny<CancellationToken>()))
            .Callback<UpdateReport, CancellationToken>((report, _) => reports.Add(report))
            .Returns(Task.CompletedTask);
        var strategy = new UpdateStrategy { Reporter = reporter.Object };
        strategy.Create(new UpdateContext
        {
            InstallPath = _root,
            UpdateVersions = new List<VersionEntry>(),
            LaunchClientAfterUpdate = false
        });

        try
        {
            strategy.ExecuteAsync().GetAwaiter().GetResult();

            Assert.Contains(reports, report => report.Status == (int)UpdateStatus.Success);
        }
        finally
        {
            EventManager.Instance.Clear();
        }
    }

    [Fact]
    public async Task Client_update_flow_drives_the_journal_to_ready()
    {
        var installPath = Path.Combine(_root, "install-flow");
        Directory.CreateDirectory(installPath);
        File.WriteAllText(Path.Combine(installPath, "app-state.txt"), "before-update");
        var packageFixture = Path.Combine(_root, "client-package.zip");
        using (var archive = ZipFile.Open(packageFixture, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(archive.CreateEntry("updated.txt").Open()))
            writer.Write("child-applied");
        byte[] packageHash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
            packageHash = sha.ComputeHash(File.ReadAllBytes(packageFixture));
        var asset = new DownloadAsset("client", "https://example.test/client.zip",
            new FileInfo(packageFixture).Length, Convert.ToHexString(packageHash), "2.0.0",
            AppType: (int)AppType.Client, PackageType: (int)PackageType.Full);
        var source = new Mock<IDownloadSource>();
        source.Setup(s => s.ListAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DownloadSourceResult
            {
                Assets = new[] { asset },
                HasMainUpdate = true
            });
        var executor = new Mock<IDownloadExecutor>();
        executor.Setup(e => e.ExecuteAsync(It.IsAny<DownloadAsset>(), It.IsAny<string>(),
                It.IsAny<IProgress<DownloadProgress>>(), It.IsAny<CancellationToken>()))
            .Returns((DownloadAsset download, string path,
                IProgress<DownloadProgress>? _, CancellationToken _) =>
            {
                File.Copy(packageFixture, path, overwrite: true);
                return Task.FromResult(new DownloadResult(download, path,
                    new FileInfo(path).Length, TimeSpan.Zero, 0, true, null));
            });

        var strategy = new ClientStrategy
        {
            DownloadSource = source.Object,
            Reporter = new Mock<IUpdateReporter>().Object,
            ProcessContractProvider = new EncryptedFileProcessContractProvider(
                Path.Combine(_root, "GeneralUpdate", "ipc"))
        };
        strategy.SetDownloadExecutor(executor.Object);
        strategy.Create(new UpdateContext
        {
            UpdateUrl = "https://example.test/update",
            ClientVersion = "1.0.0",
            AppSecretKey = "test-key",
            MainAppName = "App.exe",
            InstallPath = installPath,
            Encoding = Encoding.UTF8,
            LaunchClientAfterUpdate = false
        });

        try
        {
            await strategy.ExecuteAsync();

            Assert.True(strategy.HasPreparedClientUpdate, "Client update was not prepared.");
            var record = new DurableUpdateAttemptStore(installPath).FindActiveAttempt();
            Assert.NotNull(record);
            Assert.Equal(UpdateAttemptPhase.Ready, record.Phase);
            Assert.Equal("2.0.0", record.TargetVersion);
            Assert.True(Directory.Exists(record.PackageDirectory));
            Assert.True(Directory.Exists(record.SnapshotPath));
            Assert.Equal("before-update", File.ReadAllText(Path.Combine(record.SnapshotPath!, "app-state.txt")));
        }
        finally
        {
            EventManager.Instance.Clear();
        }
    }

    [Fact]
    public void A_killed_writer_can_be_reopened_by_a_new_process_with_the_exact_snapshot_path()
    {
        var installPath = Path.Combine(_root, "install");
        var sourcePath = CreateSource();
        var attemptId = Guid.NewGuid();
        var readyPath = Path.Combine(_root, "ready");
        using var writer = StartProbe("attempt-bind-hold", installPath, attemptId.ToString(), sourcePath, readyPath);
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(readyPath) || writer.HasExited, TimeSpan.FromSeconds(15)));
            Assert.True(File.Exists(readyPath), "The writer exited before binding its snapshot.");
            writer.Kill();
            Assert.True(writer.WaitForExit(15000));

            var output = RunProbe("attempt-read", installPath, attemptId.ToString());
            var fields = output.Split('|');
            Assert.Equal(nameof(DurableUpdateAttemptStatus.SnapshotBound), fields[0]);
            Assert.True(Directory.Exists(fields[1]));
            Assert.Equal("snapshot", File.ReadAllText(Path.Combine(fields[1], "file.txt")));
            Assert.Equal("0", fields[2]);
        }
        finally
        {
            if (!writer.HasExited) { writer.Kill(); writer.WaitForExit(); }
        }
    }

    [Fact]
    public void Missing_or_corrupt_snapshot_state_fails_closed_without_latest_backup_fallback()
    {
        var installPath = Path.Combine(_root, "install");
        var sourcePath = CreateSource();

        var store = CreateBoundAttempt(installPath, sourcePath, out var attemptId);
        var exactPath = store.GetAttempt(attemptId).SnapshotPath!;
        Directory.Delete(exactPath, true);
        Assert.Throws<DirectoryNotFoundException>(() => store.ClaimRecovery(attemptId, 0));
        Assert.Equal(DurableUpdateAttemptStatus.SnapshotBound, store.GetAttempt(attemptId).Status);

        var another = Guid.NewGuid();
        store.Begin(another);
        var missing = Path.Combine(installPath, StorageManager.BackupRootDirectory, "backup-missing-" + another.ToString("N"));
        store.ReserveSnapshot(another, missing);
        Assert.Throws<DirectoryNotFoundException>(() => store.BindSnapshot(another, missing));

        var statePath = Path.Combine(DurableUpdateAttemptStore.GetDirectory(installPath), attemptId.ToString("N") + ".state");
        File.WriteAllBytes(statePath, new byte[] { 0 });
        Assert.Throws<InvalidDataException>(() => StorageManager.CleanBackup(installPath, keepVersions: 0));
    }

    [Fact]
    public void Legacy_v1_bound_snapshot_is_still_pinned_but_cannot_be_promoted_or_verified()
    {
        var installPath = Path.Combine(_root, "legacy-install");
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory, "backup-legacy-attempt");
        Directory.CreateDirectory(snapshotPath);
        File.WriteAllText(Path.Combine(snapshotPath, "file.txt"), "legacy");
        var attemptId = Guid.NewGuid();
        WriteLegacyBoundAttempt(installPath, attemptId, snapshotPath);
        var store = new DurableUpdateAttemptStore(installPath);

        var record = store.GetAttempt(attemptId);
        Assert.Equal(DurableUpdateAttemptStatus.SnapshotBound, record.Status);
        Assert.Equal(UpdateAttemptPhase.NotStarted, record.Phase);
        Assert.Null(record.SnapshotManifestHash);
        Assert.Throws<InvalidDataException>(() =>
            store.VerifySnapshotContent(attemptId, snapshotPath, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => store.ClaimRecovery(attemptId, 0));

        StorageManager.CleanBackup(installPath, keepVersions: 0);

        Assert.True(Directory.Exists(snapshotPath));
        Assert.Null(store.GetAttempt(attemptId).SnapshotManifestHash);
    }

    [Fact]
    public async Task Child_apply_failure_survives_restart_and_replays_exact_ordered_event_over_http()
    {
        var installPath = Path.Combine(_root, "install-ordered");
        var sourcePath = CreateSource();
        var tempRoot = Path.Combine(_root, "ipc-ordered");
        var ipcDirectory = Path.Combine(tempRoot, "GeneralUpdate", "ipc");
        var queue = Path.Combine(_root, "queue");
        Directory.CreateDirectory(installPath);
        Directory.CreateDirectory(ipcDirectory);
        File.WriteAllText(Path.Combine(_root, "package.zip"), "invalid archive");
        var store = CreateBoundAttempt(installPath, sourcePath, out var attemptId);
        var contract = CreateContract(installPath, store.GetAttempt(attemptId).SnapshotPath!);
        contract.UpdateVersions[0].RecordId = 303;
        contract.ReportType = 2;
        new EncryptedFileProcessContractProvider(ipcDirectory).Send(contract);

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var server = new HttpListener();
        var url = $"http://127.0.0.1:{port}/report/";
        server.Prefixes.Add(url);
        server.Start();

        async Task<string> RespondAsync(int status)
        {
            var request = await server.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(30));
            using var reader = new StreamReader(request.Request.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync();
            request.Response.StatusCode = status;
            var bytes = Encoding.UTF8.GetBytes("{\"code\":200,\"body\":true}");
            request.Response.ContentLength64 = bytes.Length;
            await request.Response.OutputStream.WriteAsync(bytes);
            request.Response.Close();
            return body;
        }

        var firstResponse = RespondAsync(503);
        var start = CreateProbeStart("attempt-apply-ordered", queue, url);
        ConfigureProbeTemp(start, tempRoot);
        string failedDelivery;
        using (var child = Process.Start(start)!)
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync();
            var stderr = child.StandardError.ReadToEndAsync();
            failedDelivery = await firstResponse;
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(child.ExitCode == 0, await stderr);
            Assert.Contains("applied", await stdout);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); child.WaitForExit(); }
        }
        using (var db = new SqliteConnection($"Data Source={Path.Combine(queue, "ordered-reports.db")};Mode=ReadOnly;Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT payload FROM outbox ORDER BY id;";
            using var records = command.ExecuteReader();
            Assert.True(records.Read());
            Assert.Equal(failedDelivery, records.GetString(0));
            Assert.False(records.Read());
        }

        var secondResponse = RespondAsync(200);
        string replay;
        using (var restarted = StartProbe("attempt-replay-ordered", queue, url))
        try
        {
            var stdout = restarted.StandardOutput.ReadToEndAsync();
            var stderr = restarted.StandardError.ReadToEndAsync();
            replay = await secondResponse;
            await restarted.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(restarted.ExitCode == 0, await stderr);
            Assert.Contains("replayed", await stdout);
        }
        finally
        {
            if (!restarted.HasExited) { restarted.Kill(entireProcessTree: true); restarted.WaitForExit(); }
        }
        Assert.Equal(failedDelivery, replay);
        using var document = JsonDocument.Parse(replay);
        var report = document.RootElement;
        Assert.Equal(303, report.GetProperty("recordId").GetInt32());
        Assert.Equal(2, report.GetProperty("type").GetInt32());
        Assert.Equal((int)UpdateStatus.Failure, report.GetProperty("status").GetInt32());
        Assert.Equal((int)FailureCategory.Extract, report.GetProperty("category").GetInt32());
        Assert.Equal(1, report.GetProperty("sequence").GetInt64());
        Assert.NotEqual(Guid.Empty, report.GetProperty("eventId").GetGuid());
        using var reopened = new SqliteConnection($"Data Source={Path.Combine(queue, "ordered-reports.db")};Mode=ReadOnly;Pooling=False");
        reopened.Open();
        using var pending = reopened.CreateCommand();
        pending.CommandText = "SELECT COUNT(*) FROM outbox;";
        Assert.Equal(0L, (long)pending.ExecuteScalar()!);
    }

    [Fact]
    public void Competing_process_claims_are_fenced_and_stale_claim_cannot_complete()
    {
        var installPath = Path.Combine(_root, "install");
        var sourcePath = CreateSource();
        Directory.CreateDirectory(installPath);
        var store = CreateBoundAttempt(installPath, sourcePath, out var attemptId);

        using var first = StartProbe("attempt-claim", installPath, attemptId.ToString(), "0");
        using var second = StartProbe("attempt-claim", installPath, attemptId.ToString(), "0");
        var firstOutput = Finish(first);
        var secondOutput = Finish(second);
        Assert.Contains("claimed", firstOutput + "|" + secondOutput);
        Assert.Contains("stale", firstOutput + "|" + secondOutput);

        var firstClaim = store.ClaimRecovery(attemptId, 1);
        var replacement = store.ClaimRecovery(attemptId, 2);
        Assert.Throws<InvalidOperationException>(() =>
            store.Complete(attemptId, firstClaim, DurableUpdateAttemptCompletion.RecoveryCompleted));
        Assert.True(store.Complete(attemptId, replacement, DurableUpdateAttemptCompletion.RecoveryCompleted));
        Assert.False(store.Complete(attemptId, replacement, DurableUpdateAttemptCompletion.HealthyConfirmed));
        Assert.Equal(DurableUpdateAttemptStatus.RecoveryCompleted, store.GetAttempt(attemptId).Status);
    }

    [Fact]
    public void Launched_updater_rolls_back_a_verifying_attempt_end_to_end()
    {
        var installPath = Path.Combine(_root, "install-rollback");
        var tempRoot = Path.Combine(_root, "ipc-rollback");
        var ipcDirectory = Path.Combine(tempRoot, "GeneralUpdate", "ipc");
        Directory.CreateDirectory(installPath);
        Directory.CreateDirectory(ipcDirectory);
        File.WriteAllText(Path.Combine(installPath, "app-state.txt"), "before-update");

        var attemptId = Guid.NewGuid();
        var store = CreateVerifyingAttempt(installPath, out attemptId);
        var record = store.GetAttempt(attemptId);

        var contract = CreateContract(installPath, record.SnapshotPath!);
        new EncryptedFileProcessContractProvider(ipcDirectory).Send(contract);

        var start = CreateProbeStart("attempt-apply");
        ConfigureProbeTemp(start, tempRoot);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start update child.");
        Assert.Equal("applied", Finish(child));

        // The terminal journal is removed by the artifact cleanup (which re-reads the
        // on-disk phase, so the updater's stale Verifying record does not keep it alive);
        // the rolled-back outcome is asserted through the restored scene below.
        Assert.Throws<FileNotFoundException>(() => store.GetAttempt(attemptId));
        Assert.Equal("before-update", File.ReadAllText(Path.Combine(installPath, "app-state.txt")));
        Assert.Equal("snapshot", File.ReadAllText(Path.Combine(installPath, "file.txt")));
        // The probe's TEMP was redirected to tempRoot, so its per-install IPC scope
        // (and the failure-version marker) lives under tempRoot.
        var markerPath = Path.Combine(tempRoot, "GeneralUpdate", "ipc",
            InstallScope.Compute(installPath), "UpgradeFail.enc");
        Assert.True(File.Exists(markerPath), $"Missing failure-version marker: {markerPath}");
        Assert.False(Directory.Exists(record.SnapshotPath), "The snapshot should be cleaned up after a rollback.");
        Assert.False(Directory.Exists(record.PackageDirectory), "The package directory should be cleaned up after a rollback.");
        Assert.Null(store.FindActiveAttempt());
    }

    // ────────────────────────── helpers ──────────────────────────

    private string CreateSource()
    {
        var sourcePath = Path.Combine(_root, "source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourcePath);
        File.WriteAllText(Path.Combine(sourcePath, "file.txt"), "snapshot");
        File.WriteAllText(Path.Combine(_root, "package.zip"), "invalid archive");
        return sourcePath;
    }

    /// <summary>Reserves, backs up and binds a real snapshot for an already-created attempt.</summary>
    private static string BindSnapshot(string installPath, DurableUpdateAttemptStore store, Guid attemptId)
    {
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory,
            "backup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + attemptId.ToString("N"));
        var sourcePath = Path.Combine(installPath, "source-" + attemptId.ToString("N"));
        Directory.CreateDirectory(sourcePath);
        File.WriteAllText(Path.Combine(sourcePath, "file.txt"), "snapshot");
        store.ReserveSnapshot(attemptId, snapshotPath);
        StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
            rejectReparsePoints: true);
        store.BindSnapshot(attemptId, snapshotPath);
        return snapshotPath;
    }

    /// <summary>
    /// Drives an attempt through the full client-side phase order:
    /// Downloading → snapshot binding → Ready → Installing → Verifying.
    /// </summary>
    private DurableUpdateAttemptStore CreateVerifyingAttempt(string installPath, out Guid attemptId)
    {
        var store = CreateInstallingAttempt(installPath, out attemptId);
        store.MarkVerifying(attemptId, TimeSpan.FromSeconds(60), null);
        return store;
    }

    /// <summary>Drives an attempt through Downloading → snapshot binding → Ready → Installing.</summary>
    private DurableUpdateAttemptStore CreateInstallingAttempt(string installPath, out Guid attemptId)
    {
        var store = CreateReadyAttempt(installPath, out attemptId);
        store.ClaimInstalling(attemptId, launcherPid: 0);
        return store;
    }

    /// <summary>Drives an attempt through Downloading → snapshot binding → Ready.</summary>
    private DurableUpdateAttemptStore CreateReadyAttempt(string installPath, out Guid attemptId)
    {
        var sourcePath = CreateSource();
        attemptId = Guid.NewGuid();
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory,
            "backup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + attemptId.ToString("N"));
        var store = new DurableUpdateAttemptStore(installPath);
        store.Begin(attemptId);
        var packageDirectory = Path.Combine(installPath, "packages", attemptId.ToString("N"));
        Directory.CreateDirectory(packageDirectory);
        store.MarkDownloading(attemptId, "2.0.0", packageDirectory, isForcibly: false);
        store.ReserveSnapshot(attemptId, snapshotPath);
        StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
            rejectReparsePoints: true);
        store.BindSnapshot(attemptId, snapshotPath);
        store.MarkReady(attemptId);
        return store;
    }

    private DurableUpdateAttemptStore CreateBoundAttempt(string installPath, string sourcePath, out Guid attemptId)
    {
        attemptId = Guid.NewGuid();
        var snapshotPath = Path.Combine(installPath, StorageManager.BackupRootDirectory,
            "backup-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + attemptId.ToString("N"));
        var store = new DurableUpdateAttemptStore(installPath);
        store.Begin(attemptId);
        store.ReserveSnapshot(attemptId, snapshotPath);
        StorageManager.Backup(sourcePath, snapshotPath, Array.Empty<string>(), createOnly: true,
            rejectReparsePoints: true);
        store.BindSnapshot(attemptId, snapshotPath);
        return store;
    }

    private ProcessContract CreateContract(string installPath, string snapshotPath)
    {
        return ConfigurationMapper.MapToProcessContract(new UpdateContext
        {
            MainAppName = "App.exe",
            InstallPath = installPath,
            ClientVersion = "1.0.0",
            LastVersion = "2.0.0",
            AppSecretKey = "test-key",
            BackupDirectory = snapshotPath,
            TempPath = _root,
            Encoding = Encoding.UTF8,
            Format = Format.Zip,
            PatchEnabled = false,
            LaunchClientAfterUpdate = false
        }, new List<VersionEntry>
        {
            new()
            {
                Name = "package",
                Version = "2.0.0",
                Hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    File.ReadAllBytes(Path.Combine(_root, "package.zip")))),
                AppType = (int)AppType.Client,
                PackageType = (int)PackageType.Full
            }
        },
            BlackDefaults.DefaultFormats, BlackDefaults.DefaultFiles, BlackDefaults.DefaultDirectories);
    }

    private static void ConfigureProbeTemp(ProcessStartInfo start, string tempRoot)
    {
        start.EnvironmentVariables["TEMP"] = tempRoot;
        start.EnvironmentVariables["TMP"] = tempRoot;
        start.EnvironmentVariables["TMPDIR"] = tempRoot;
    }

    private static void WriteLegacyBoundAttempt(string installPath, Guid attemptId, string snapshotPath)
    {
        var journalDirectory = DurableUpdateAttemptStore.GetDirectory(installPath);
        Directory.CreateDirectory(journalDirectory);
        byte[] payload;
        using (var memory = new MemoryStream())
        {
            using (var writer = new BinaryWriter(memory, Encoding.UTF8, true))
            {
                writer.Write(1);
                writer.Write(attemptId.ToByteArray());
                writer.Write((int)DurableUpdateAttemptStatus.SnapshotBound);
                writer.Write(0L);
                writer.Write(false);
                writer.Write(true);
                writer.Write(snapshotPath);
            }
            payload = memory.ToArray();
        }

        byte[] hash;
        using (var sha = System.Security.Cryptography.SHA256.Create())
            hash = sha.ComputeHash(payload);
        var bytes = new byte[payload.Length + hash.Length];
        Buffer.BlockCopy(payload, 0, bytes, 0, payload.Length);
        Buffer.BlockCopy(hash, 0, bytes, payload.Length, hash.Length);
        File.WriteAllBytes(Path.Combine(journalDirectory, attemptId.ToString("N") + ".state"), bytes);
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(link);
        start.ArgumentList.Add(target);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to create junction.");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"Failed to create junction: {stdout} {stderr}");
    }

    private static Process StartProbe(params string[] args)
    {
        var start = CreateProbeStart(args);
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start durable-attempt probe.");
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

    private static string RunProbe(params string[] args)
    {
        using var process = StartProbe(args);
        return Finish(process);
    }

    private static string Finish(Process process)
    {
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000))
        {
            process.Kill();
            process.WaitForExit();
            throw new Xunit.Sdk.XunitException(
                $"The durable-attempt probe did not exit. stdout: {standardOutput.GetAwaiter().GetResult()} " +
                $"stderr: {standardError.GetAwaiter().GetResult()}");
        }
        var stderr = standardError.GetAwaiter().GetResult();
        Assert.Equal(0, process.ExitCode);
        Assert.Empty(stderr);
        return standardOutput.GetAwaiter().GetResult()
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault()?.Trim() ?? string.Empty;
    }

    [Fact]
    public void TryBeginDownloadingAttempt_creates_a_fresh_attempt_owned_by_the_caller()
    {
        var installPath = Path.Combine(_root, "install-fresh");
        Directory.CreateDirectory(installPath);
        var store = new DurableUpdateAttemptStore(installPath);
        var stateRoot = UpdateStateDirectory.ForInstall(installPath);

        var record = store.TryBeginDownloadingAttempt(stateRoot, "2.0.0", isForcibly: false);

        Assert.Equal(UpdateAttemptPhase.Downloading, record.Phase);
        Assert.Equal(Process.GetCurrentProcess().Id, record.LauncherPid);
        Assert.Equal("2.0.0", record.TargetVersion);
        Assert.True(Directory.Exists(record.PackageDirectory));
    }

    [Fact]
    public void TryBeginDownloadingAttempt_takes_over_an_attempt_whose_owner_is_gone()
    {
        var installPath = Path.Combine(_root, "install-takeover");
        Directory.CreateDirectory(installPath);
        var store = new DurableUpdateAttemptStore(installPath);
        var stateRoot = UpdateStateDirectory.ForInstall(installPath);

        // Simulate an owner that died mid-download: a Downloading attempt with an
        // unknown (pid 0) owner.
        var attemptId = store.BeginAttempt();
        var packageDirectory = Path.Combine(installPath, "packages", attemptId.ToString("N"));
        Directory.CreateDirectory(packageDirectory);
        store.MarkDownloading(attemptId, "2.0.0", packageDirectory, isForcibly: false, ownerPid: 0);

        var record = store.TryBeginDownloadingAttempt(stateRoot, "3.0.0", isForcibly: false);

        // The existing attempt identity is preserved and ownership moves to this process.
        Assert.Equal(attemptId, record.AttemptId);
        Assert.Equal(UpdateAttemptPhase.Downloading, record.Phase);
        Assert.Equal(Process.GetCurrentProcess().Id, record.LauncherPid);
        Assert.Equal(packageDirectory, record.PackageDirectory);
        // The takeover must be persisted, not just echoed back.
        Assert.Equal(Process.GetCurrentProcess().Id, store.GetAttempt(attemptId).LauncherPid);
    }

    [Fact]
    public void TryBeginDownloadingAttempt_yields_to_a_live_foreign_owner()
    {
        var installPath = Path.Combine(_root, "install-live-owner");
        Directory.CreateDirectory(installPath);
        var store = new DurableUpdateAttemptStore(installPath);
        var stateRoot = UpdateStateDirectory.ForInstall(installPath);

        using var owner = StartLongLivedProcess();
        var attemptId = store.BeginAttempt();
        var packageDirectory = Path.Combine(installPath, "packages", attemptId.ToString("N"));
        Directory.CreateDirectory(packageDirectory);
        store.MarkDownloading(attemptId, "2.0.0", packageDirectory, isForcibly: false, ownerPid: owner.Id);
        try
        {
            var record = store.TryBeginDownloadingAttempt(stateRoot, "3.0.0", isForcibly: false);

            Assert.Equal(attemptId, record.AttemptId);
            Assert.Equal(owner.Id, record.LauncherPid); // unchanged: a live owner exists, caller must yield
            Assert.Equal(owner.Id, store.GetAttempt(attemptId).LauncherPid);
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
        }
    }

    [Fact]
    public void MarkLauncherPid_updates_a_verifying_attempt_and_rejects_other_phases()
    {
        var installPath = Path.Combine(_root, "install-pid");
        Directory.CreateDirectory(installPath);
        var store = CreateVerifyingAttempt(installPath, out var attemptId);

        store.MarkLauncherPid(attemptId, Process.GetCurrentProcess().Id);
        Assert.Equal(Process.GetCurrentProcess().Id, store.GetAttempt(attemptId).LauncherPid);

        var notVerifying = store.BeginAttempt();
        Assert.Throws<InvalidOperationException>(() => store.MarkLauncherPid(notVerifying, 1234));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.MarkLauncherPid(attemptId, 0));
    }

    [Fact]
    public void IsProcessAlive_classifies_pids_conservatively()
    {
        Assert.True(DurableUpdateAttemptStore.IsProcessAlive(Process.GetCurrentProcess().Id));
        Assert.False(DurableUpdateAttemptStore.IsProcessAlive(0));
        Assert.False(DurableUpdateAttemptStore.IsProcessAlive(-1));
    }

    [Fact]
    public void IsOwnerAlive_rejects_recycled_pids_by_start_time()
    {
        var self = Process.GetCurrentProcess();
        var ownStartUtcTicks = self.StartTime.ToUniversalTime().Ticks;

        // Same pid + matching start time → alive; pid-only probe (0 ticks) → alive.
        Assert.True(DurableUpdateAttemptStore.IsOwnerAlive(self.Id, ownStartUtcTicks));
        Assert.True(DurableUpdateAttemptStore.IsOwnerAlive(self.Id, 0));

        // Same pid but a start time that cannot be ours → the pid was recycled.
        var bogus = DateTime.UtcNow.AddHours(-1).Ticks;
        Assert.False(DurableUpdateAttemptStore.IsOwnerAlive(self.Id, bogus));
        Assert.False(DurableUpdateAttemptStore.IsOwnerAlive(self.Id, DateTime.MinValue.Ticks + 1));
    }

    [Fact]
    public void CleanupAttemptArtifacts_removes_terminal_journal_but_keeps_open_attempt()
    {
        var installPath = Path.Combine(_root, "install-terminal-cleanup");
        Directory.CreateDirectory(installPath);
        var store = new DurableUpdateAttemptStore(installPath);
        var journalDirectory = DurableUpdateAttemptStore.GetDirectory(installPath);

        // Terminal (Failed): the journal and its creation sentinel are removed.
        var terminal = store.BeginAttempt();
        store.MarkDownloading(terminal, "2.0.0", Path.Combine(installPath, "pkg-a"), isForcibly: false);
        store.MarkFailed(terminal);
        store.CleanupAttemptArtifacts(store.GetAttempt(terminal));
        Assert.False(File.Exists(Path.Combine(journalDirectory, terminal.ToString("N") + ".state")));
        Assert.False(File.Exists(Path.Combine(journalDirectory, terminal.ToString("N") + ".created")));
        Assert.Null(store.FindActiveAttempt());

        // Non-terminal (Downloading): the journal must survive for recovery.
        var open = store.BeginAttempt();
        store.MarkDownloading(open, "2.0.0", Path.Combine(installPath, "pkg-b"), isForcibly: false);
        store.CleanupAttemptArtifacts(store.GetAttempt(open));
        Assert.True(File.Exists(Path.Combine(journalDirectory, open.ToString("N") + ".state")));
        Assert.Equal(UpdateAttemptPhase.Downloading, store.GetAttempt(open).Phase);
    }

    [Fact]
    public void Cross_process_single_flight_yields_to_live_owner_and_takes_over_after_exit()
    {
        var installPath = Path.Combine(_root, "install-xprocess-live");
        Directory.CreateDirectory(installPath);
        var stateRoot = UpdateStateDirectory.ForInstall(installPath);
        var readyFile = Path.Combine(_root, "xprocess-live.ready");

        using var owner = StartProbe("attempt-begin-live", installPath, stateRoot, readyFile);
        try
        {
            // Wait until the live owner probe has journalled its attempt.
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(readyFile))
            {
                Assert.True(DateTime.UtcNow < deadline, "The live-owner probe never became ready.");
                if (owner.HasExited) throw new Xunit.Sdk.XunitException("The live-owner probe exited early.");
                Thread.Sleep(100);
            }

            var parts = File.ReadAllText(readyFile).Split('|');
            var attemptId = Guid.Parse(parts[0]);
            var ownerPid = int.Parse(parts[1]);

            // A second instance must yield to the live owner: same attempt, unchanged pid.
            var store = new DurableUpdateAttemptStore(installPath);
            var yielded = store.TryBeginDownloadingAttempt(stateRoot, "3.0.0", isForcibly: false);
            Assert.Equal(attemptId, yielded.AttemptId);
            Assert.Equal(UpdateAttemptPhase.Downloading, yielded.Phase);
            Assert.Equal(ownerPid, yielded.LauncherPid);

            // The owner dies; the next instance takes the same attempt over in place.
            owner.Kill();
            owner.WaitForExit();
            var takeover = store.TryBeginDownloadingAttempt(stateRoot, "3.0.0", isForcibly: false);
            Assert.Equal(attemptId, takeover.AttemptId);
            Assert.Equal(Process.GetCurrentProcess().Id, takeover.LauncherPid);
            Assert.Equal(Process.GetCurrentProcess().Id, store.GetAttempt(attemptId).LauncherPid);
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
        }
    }

    [Fact]
    public void Cross_process_dead_owner_attempt_is_taken_over()
    {
        var installPath = Path.Combine(_root, "install-xprocess-dead");
        Directory.CreateDirectory(installPath);
        var stateRoot = UpdateStateDirectory.ForInstall(installPath);

        // Another process created an attempt (journalling its own pid) and exited.
        var output = RunProbe("attempt-begin-exit", installPath, stateRoot);
        var parts = output.Split('|');
        var attemptId = Guid.Parse(parts[0]);

        var store = new DurableUpdateAttemptStore(installPath);
        var takeover = store.TryBeginDownloadingAttempt(stateRoot, "3.0.0", isForcibly: false);

        Assert.Equal(attemptId, takeover.AttemptId);
        Assert.Equal(UpdateAttemptPhase.Downloading, takeover.Phase);
        Assert.Equal(Process.GetCurrentProcess().Id, takeover.LauncherPid);
        // The ownership transfer is persisted for later recovery decisions.
        Assert.Equal(Process.GetCurrentProcess().Id, store.GetAttempt(attemptId).LauncherPid);
    }

    /// <summary>Starts a helper process that is guaranteed to stay alive for a few seconds.</summary>
    private static Process StartLongLivedProcess()
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo { FileName = "cmd.exe", Arguments = "/c timeout /t 10 /nobreak >nul", CreateNoWindow = true, UseShellExecute = false }
            : new ProcessStartInfo { FileName = "/bin/sh", Arguments = "-c \"sleep 10\"", CreateNoWindow = true, UseShellExecute = false };
        return Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start the helper process.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
