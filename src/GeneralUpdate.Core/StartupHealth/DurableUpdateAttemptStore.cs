using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace GeneralUpdate.Core.StartupHealth;

/// <summary>
/// Durable journal for update attempts and their exact backup snapshots.
/// This store records metadata and fences cooperating recovery claimants; it never restores files.
/// </summary>
public sealed class DurableUpdateAttemptStore
{
    private const int LegacyFormatVersion = 1;
    private const int SnapshotIdentityFormatVersion = 2;
    private const int PhaseFormatVersion = 3;
    // v4: OwnerStartTimeTicks — pid reuse makes a bare LauncherPid unreliable, so the
    // recorded owner also carries its process start time (UTC ticks, 0 = unknown/legacy).
    private const int FormatVersion = 4;
    private readonly string _installPath;
    private readonly string _directory;

    public DurableUpdateAttemptStore(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            throw new ArgumentException("An installation path is required.", nameof(installPath));
        _installPath = Path.GetFullPath(installPath);
        _directory = GetDirectory(_installPath);
    }

    /// <summary>The stable journal directory used for an installation.</summary>
    public static string GetDirectory(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            throw new ArgumentException("An installation path is required.", nameof(installPath));
        return Path.Combine(Path.GetFullPath(installPath), GeneralUpdate.Core.FileSystem.StorageManager.BackupRootDirectory,
            GeneralUpdate.Core.FileSystem.StorageManager.AttemptDirectoryName);
    }

    internal static string GetSnapshotManifestPath(string installPath, Guid attemptId)
    {
        ValidateId(attemptId);
        return DurableUpdateSnapshotManifest.ManifestPath(installPath, attemptId);
    }

    /// <summary>
    /// Creates a new attempt. IDs are caller-selected and must never be reused, including
    /// after an interrupted creation.
    /// </summary>
    public void Begin(Guid attemptId)
    {
        ValidateId(attemptId);
        WithLock(() => BeginUnlocked(attemptId));
    }

    private void BeginUnlocked(Guid attemptId)
    {
        var path = StatePath(attemptId);
        var creationPath = CreationPath(attemptId);
        if (File.Exists(path) || File.Exists(creationPath))
            throw new InvalidOperationException($"Update attempt {attemptId} already exists.");
        using (var creation = new FileStream(creationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            creation.Flush(true);
        WriteState(path, new AttemptState(attemptId));
    }

    /// <summary>
    /// Pins the intended backup path before copying starts, so concurrent retention cannot
    /// delete it. The path is not a bound snapshot until <see cref="BindSnapshot"/> succeeds.
    /// </summary>
    public void ReserveSnapshot(Guid attemptId, string snapshotPath)
    {
        ValidateId(attemptId);
        var fullPath = ValidateSnapshotPath(snapshotPath);
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequireStatus(state, DurableUpdateAttemptStatus.Pending);
            state.SnapshotPath = fullPath;
            state.Status = DurableUpdateAttemptStatus.SnapshotReserved;
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Publishes a content manifest and binds it to the exact reserved path after
    /// the real backup operation has completed. No latest-backup fallback is used.
    /// </summary>
    public void BindSnapshot(Guid attemptId, string snapshotPath)
    {
        ValidateId(attemptId);
        var fullPath = ValidateSnapshotPath(snapshotPath);
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequireStatus(state, DurableUpdateAttemptStatus.SnapshotReserved);
            if (!PathEquals(state.SnapshotPath!, fullPath))
                throw new InvalidOperationException("The completed backup does not match the reserved snapshot path.");
            if (!Directory.Exists(fullPath))
                throw new DirectoryNotFoundException($"The reserved update snapshot was not created: {fullPath}");
            if (state.JournalVersion == LegacyFormatVersion)
                throw new InvalidOperationException("A legacy reserved snapshot cannot be promoted without a content identity.");
            state.SnapshotManifestHash = DurableUpdateSnapshotManifest.CreateAndPublish(_installPath, attemptId, fullPath);
            state.Status = DurableUpdateAttemptStatus.SnapshotBound;
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Verifies the bound manifest identity and every file and directory in the exact snapshot.
    /// This detects changed content but does not prevent writes after verification.
    /// </summary>
    public void VerifySnapshotContent(Guid attemptId, string snapshotPath, string expectedManifestHash)
    {
        ValidateId(attemptId);
        var fullPath = ValidateSnapshotPath(snapshotPath);
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequireStatus(state, DurableUpdateAttemptStatus.SnapshotBound);
            if (state.SnapshotPath == null || !PathEquals(state.SnapshotPath, fullPath))
                throw new InvalidDataException("The process contract does not match the journal's bound snapshot.");
            if (string.IsNullOrEmpty(state.SnapshotManifestHash))
                throw new InvalidDataException("The bound snapshot has no verifiable content identity.");
            if (!string.Equals(state.SnapshotManifestHash, expectedManifestHash, StringComparison.Ordinal))
                throw new InvalidDataException("The process contract does not match the journal's snapshot content identity.");
            DurableUpdateSnapshotManifest.Verify(_installPath, attemptId, fullPath, state.SnapshotManifestHash);
        });
    }

    /// <summary>Reopens the durable attempt after a process restart.</summary>
    public DurableUpdateAttemptRecord GetAttempt(Guid attemptId)
    {
        ValidateId(attemptId);
        return WithLock(() => ToRecord(ReadState(attemptId)));
    }

    /// <summary>
    /// Claims recovery at the expected fence. Use fence 0 for the first claim. A caller may
    /// supersede a prior claimant only after independently establishing that claimant is no
    /// longer authorized to act. Concurrent claimants using the same fence cannot both win.
    /// </summary>
    public DurableUpdateAttemptClaim ClaimRecovery(Guid attemptId, long expectedFence)
    {
        ValidateId(attemptId);
        if (expectedFence < 0) throw new ArgumentOutOfRangeException(nameof(expectedFence));
        return WithLock(() =>
        {
            var state = ReadState(attemptId);
            if (state.Status != DurableUpdateAttemptStatus.SnapshotBound)
                throw new InvalidOperationException("Recovery requires an active attempt with a bound snapshot.");
            if (state.Phase != UpdateAttemptPhase.NotStarted &&
                state.Phase != UpdateAttemptPhase.Installing &&
                state.Phase != UpdateAttemptPhase.Verifying)
                throw new InvalidOperationException($"Recovery is only available while an install was claimed or the new version is awaiting health confirmation (current phase {state.Phase}).");
            if (state.SnapshotPath == null || !Directory.Exists(state.SnapshotPath))
                throw new DirectoryNotFoundException($"The bound update snapshot is missing: {state.SnapshotPath}");
            if (string.IsNullOrEmpty(state.SnapshotManifestHash))
                throw new InvalidDataException("The bound update snapshot has no verifiable content identity.");
            DurableUpdateSnapshotManifest.Verify(_installPath, attemptId, state.SnapshotPath, state.SnapshotManifestHash);
            if (state.Fence != expectedFence)
                throw new InvalidOperationException($"Stale recovery fence {expectedFence}; current fence is {state.Fence}.");
            state.Fence = checked(state.Fence + 1);
            state.ClaimId = Guid.NewGuid();
            WriteState(StatePath(attemptId), state);
            return new DurableUpdateAttemptClaim(attemptId, state.Fence, state.ClaimId.Value);
        });
    }

    /// <summary>
    /// Closes an attempt only with the current fenced claim. The caller must supply external
    /// evidence of health or completed recovery; this method does not infer either outcome.
    /// </summary>
    public bool Complete(Guid attemptId, DurableUpdateAttemptClaim claim, DurableUpdateAttemptCompletion completion)
    {
        ValidateId(attemptId);
        if (claim == null) throw new ArgumentNullException(nameof(claim));
        if (claim.AttemptId != attemptId) throw new ArgumentException("The claim belongs to another attempt.", nameof(claim));
        if (completion != DurableUpdateAttemptCompletion.HealthyConfirmed &&
            completion != DurableUpdateAttemptCompletion.RecoveryCompleted)
            throw new ArgumentOutOfRangeException(nameof(completion));

        return WithLock(() =>
        {
            var state = ReadState(attemptId);
            if (state.Status == DurableUpdateAttemptStatus.HealthyConfirmed ||
                state.Status == DurableUpdateAttemptStatus.RecoveryCompleted)
                return false;
            if (state.Status != DurableUpdateAttemptStatus.SnapshotBound ||
                state.Fence != claim.Fence || state.ClaimId != claim.ClaimId)
                throw new InvalidOperationException("The recovery claim is stale or no longer owns this attempt.");
            state.Status = completion == DurableUpdateAttemptCompletion.HealthyConfirmed
                ? DurableUpdateAttemptStatus.HealthyConfirmed
                : DurableUpdateAttemptStatus.RecoveryCompleted;
            WriteState(StatePath(attemptId), state);
            return true;
        });
    }

    /// <summary>
    /// Creates a Core-managed attempt with a fresh identity and returns it. The journal is the
    /// durable record, so callers do not need to persist the identifier before calling this method.
    /// </summary>
    public Guid BeginAttempt()
    {
        var id = Guid.NewGuid();
        Begin(id);
        return id;
    }

    /// <summary>
    /// Marks the attempt as downloading packages into <paramref name="packageDirectory"/>.
    /// Only valid on a fresh attempt (<see cref="UpdateAttemptPhase.NotStarted"/>).
    /// </summary>
    public void MarkDownloading(Guid attemptId, string targetVersion, string packageDirectory, bool isForcibly)
        => MarkDownloading(attemptId, targetVersion, packageDirectory, isForcibly, ownerPid: 0);

    /// <summary>
    /// Marks the attempt as downloading and records the owning process (<paramref name="ownerPid"/>),
    /// so a racing application instance can tell a live preparation from an interrupted one.
    /// </summary>
    public void MarkDownloading(Guid attemptId, string targetVersion, string packageDirectory, bool isForcibly, int ownerPid)
    {
        ValidateId(attemptId);
        if (string.IsNullOrWhiteSpace(targetVersion))
            throw new ArgumentException("A target version is required.", nameof(targetVersion));
        if (string.IsNullOrWhiteSpace(packageDirectory))
            throw new ArgumentException("A package directory is required.", nameof(packageDirectory));
        WithLock(() => MarkDownloadingUnlocked(attemptId, targetVersion, packageDirectory, isForcibly, ownerPid));
    }

    private void MarkDownloadingUnlocked(Guid attemptId, string targetVersion, string packageDirectory, bool isForcibly, int ownerPid)
    {
        var state = ReadState(attemptId);
        RequirePhase(state, UpdateAttemptPhase.NotStarted);
        RequireStatus(state, DurableUpdateAttemptStatus.Pending);
        state.Phase = UpdateAttemptPhase.Downloading;
        state.TargetVersion = targetVersion;
        state.PackageDirectory = packageDirectory;
        state.IsForcibly = isForcibly;
        state.LauncherPid = ownerPid;
        state.OwnerStartTimeTicks = GetProcessStartUtcTicks(ownerPid);
        WriteState(StatePath(attemptId), state);
    }

    /// <summary>
    /// Atomically begins a downloading attempt for this installation — the single-flight
    /// entry point for concurrent update checks. When an active attempt already exists:
    /// a <see cref="UpdateAttemptPhase.Downloading"/> attempt owned by a live process is
    /// returned unchanged; a Downloading attempt whose owner process is gone is taken over
    /// in place (this process becomes the recorded owner, the attempt identity and its
    /// partial package directory are preserved); any other phase is returned unchanged.
    /// </summary>
    /// <returns>The active attempt record. The caller may proceed with the attempt only when
    /// <see cref="DurableUpdateAttemptRecord.Phase"/> is <see cref="UpdateAttemptPhase.Downloading"/>
    /// <em>and</em> <see cref="DurableUpdateAttemptRecord.LauncherPid"/> equals the current
    /// process id — meaning this call created the attempt or took it over. Any other result
    /// means a live owner exists and the caller must yield this update cycle.</returns>
    public DurableUpdateAttemptRecord TryBeginDownloadingAttempt(
        string stateRoot, string targetVersion, bool isForcibly)
    {
        if (string.IsNullOrWhiteSpace(stateRoot))
            throw new ArgumentException("A state root is required.", nameof(stateRoot));
        return WithLock(() =>
        {
            var currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            var existing = FindActiveAttemptUnlocked();
            if (existing != null)
            {
                if (existing.Phase == UpdateAttemptPhase.Downloading &&
                    existing.LauncherPid != currentPid)
                {
                    // A live owner keeps the attempt; a dead one (or a recycled pid whose
                    // start time no longer matches the journal) is taken over in place so
                    // the attempt identity and partial package directory are reused.
                    var state = ReadState(existing.AttemptId);
                    if (state.Phase == UpdateAttemptPhase.Downloading &&
                        !IsOwnerAlive(state.LauncherPid, state.OwnerStartTimeTicks))
                    {
                        state.LauncherPid = currentPid;
                        state.OwnerStartTimeTicks = GetProcessStartUtcTicks(currentPid);
                        WriteState(StatePath(existing.AttemptId), state);
                        return ToRecord(state);
                    }
                }
                return existing;
            }

            var attemptId = Guid.NewGuid();
            BeginUnlocked(attemptId);
            var packageDirectory = FileSystem.UpdateStateDirectory.PackagesDirectory(stateRoot, attemptId);
            MarkDownloadingUnlocked(attemptId, targetVersion, packageDirectory, isForcibly, currentPid);
            return ToRecord(ReadState(attemptId));
        });
    }

    /// <summary>
    /// Probes whether <paramref name="pid"/> refers to a live process. Unknown or invalid
    /// ids (including 0) count as dead so an attempt without a recorded owner can be taken
    /// over; ambiguous probe failures count as alive (conservative: never steal a live
    /// owner's attempt).
    /// </summary>
    internal static bool IsProcessAlive(int pid) => IsOwnerAlive(pid, ownerStartTimeUtcTicks: 0);

    /// <summary>
    /// Probes whether an attempt owner is still around. When the journal carries the
    /// owner's process start time, a recycled pid no longer counts as alive: the start
    /// times must match within a small tolerance. Unknown pids (0) and legacy records
    /// without a timestamp fall back to the pid-only probe; ambiguous probe failures are
    /// conservative (alive) so a live owner's attempt is never stolen.
    /// </summary>
    internal static bool IsOwnerAlive(int pid, long ownerStartTimeUtcTicks)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process == null || process.HasExited) return false;
            if (ownerStartTimeUtcTicks > 0)
            {
                try
                {
                    var startedUtc = process.StartTime.ToUniversalTime();
                    var delta = Math.Abs((startedUtc - new DateTime(ownerStartTimeUtcTicks, DateTimeKind.Utc)).TotalSeconds);
                    if (delta > 2) return false; // pid was recycled to a different process
                }
                catch (InvalidOperationException)
                {
                    return true; // exited between HasExited and StartTime — treat as alive
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    return true; // access denied — conservative: never steal
                }
            }
            return true;
        }
        catch (ArgumentException)
        {
            return false; // already exited
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DurableUpdateAttemptStore: could not probe process {pid}, assuming alive: {ex.Message}");
            return true;
        }
    }

    /// <summary>UTC ticks of a process's start time, best effort (0 when it cannot be read).</summary>
    private static long GetProcessStartUtcTicks(int pid)
    {
        if (pid <= 0) return 0;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process?.StartTime.ToUniversalTime().Ticks ?? 0;
        }
        catch
        {
            return 0; // exited before the start time could be read
        }
    }

    /// <summary>
    /// Updates the recorded launcher process of a verifying attempt, so a recovery-relaunched
    /// updater waits for the <em>current</em> application process to exit before restoring
    /// files (the pid recorded at install time is stale in that scenario).
    /// </summary>
    public void MarkLauncherPid(Guid attemptId, int launcherPid)
    {
        ValidateId(attemptId);
        if (launcherPid <= 0) throw new ArgumentOutOfRangeException(nameof(launcherPid));
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequirePhase(state, UpdateAttemptPhase.Verifying);
            state.LauncherPid = launcherPid;
            state.OwnerStartTimeTicks = GetProcessStartUtcTicks(launcherPid);
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Marks the attempt as ready to install. Requires the pre-update snapshot to be bound
    /// (<see cref="BindSnapshot"/>) so rollback stays possible while packages wait.
    /// </summary>
    public void MarkReady(Guid attemptId)
    {
        ValidateId(attemptId);
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequirePhase(state, UpdateAttemptPhase.Downloading);
            RequireStatus(state, DurableUpdateAttemptStatus.SnapshotBound);
            state.Phase = UpdateAttemptPhase.Ready;
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Attempts the exclusive Ready → Installing transition (single-flight install claim).
    /// Returns <c>true</c> when this call performed the claim; <c>false</c> when another
    /// process already claimed the install. <paramref name="launcherPid"/> records the
    /// process the updater should wait for before replacing files (0 when unknown).
    /// </summary>
    public bool ClaimInstalling(Guid attemptId, int launcherPid)
    {
        ValidateId(attemptId);
        return WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequireStatus(state, DurableUpdateAttemptStatus.SnapshotBound);
            if (state.Phase == UpdateAttemptPhase.Installing) return false;
            RequirePhase(state, UpdateAttemptPhase.Ready);
            state.Phase = UpdateAttemptPhase.Installing;
            state.LauncherPid = launcherPid;
            state.OwnerStartTimeTicks = GetProcessStartUtcTicks(launcherPid);
            WriteState(StatePath(attemptId), state);
            return true;
        });
    }

    /// <summary>
    /// Marks the attempt as awaiting the new version's health confirmation, with the UTC
    /// deadline after which the update is considered failed. <paramref name="postInstallPathsHash"/>
    /// binds the identity of the post-install path inventory used for exact rollback.
    /// </summary>
    public void MarkVerifying(Guid attemptId, TimeSpan verificationWindow, string? postInstallPathsHash,
        int reportRecordId = 0, int reportRecordType = 0)
    {
        ValidateId(attemptId);
        if (verificationWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(verificationWindow));
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            RequirePhase(state, UpdateAttemptPhase.Installing);
            state.Phase = UpdateAttemptPhase.Verifying;
            state.VerificationDeadlineTicks = DateTime.UtcNow.Add(verificationWindow).Ticks;
            state.PostInstallPathsHash = postInstallPathsHash;
            state.ReportRecordId = reportRecordId;
            state.ReportRecordType = reportRecordType;
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Records a successful health confirmation for the new version. Returns <c>false</c> when
    /// the attempt already reached a terminal outcome. Any cooperating process may confirm.
    /// </summary>
    public bool MarkCommitted(Guid attemptId)
    {
        ValidateId(attemptId);
        return WithLock(() =>
        {
            var state = ReadState(attemptId);
            if (state.Phase == UpdateAttemptPhase.Committed ||
                state.Status == DurableUpdateAttemptStatus.HealthyConfirmed ||
                state.Status == DurableUpdateAttemptStatus.RecoveryCompleted)
                return false;
            RequirePhase(state, UpdateAttemptPhase.Verifying);
            if (state.Fence > 0)
            {
                // A recovery claim exists: the snapshot is being restored right now and
                // must not race a commit that would delete it mid-restore.
                GeneralTracer.Warn($"DurableUpdateAttemptStore: attempt {attemptId} has an active recovery claim; health confirmation rejected.");
                return false;
            }
            state.Phase = UpdateAttemptPhase.Committed;
            state.Status = DurableUpdateAttemptStatus.HealthyConfirmed;
            WriteState(StatePath(attemptId), state);
            return true;
        });
    }

    /// <summary>
    /// Records that the pre-update snapshot was restored. Requires the claim returned by
    /// <see cref="ClaimRecovery"/> so only the recovery owner can close the attempt.
    /// </summary>
    public void MarkRolledBack(Guid attemptId, DurableUpdateAttemptClaim claim)
    {
        ValidateId(attemptId);
        if (claim == null) throw new ArgumentNullException(nameof(claim));
        if (claim.AttemptId != attemptId)
            throw new ArgumentException("The claim belongs to another attempt.", nameof(claim));
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            if (state.Phase == UpdateAttemptPhase.RolledBack ||
                state.Status == DurableUpdateAttemptStatus.RecoveryCompleted)
                return;
            RequirePhase(state, UpdateAttemptPhase.Verifying);
            if (state.Fence != claim.Fence || state.ClaimId != claim.ClaimId)
                throw new InvalidOperationException("The recovery claim is stale or no longer owns this attempt.");
            state.Phase = UpdateAttemptPhase.RolledBack;
            state.Status = DurableUpdateAttemptStatus.RecoveryCompleted;
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Aborts an attempt without reaching the verifying phase (download, verification or
    /// package-apply failure). The snapshot, if one was bound, is left in place — the caller
    /// decides whether to clean it up or preserve it for manual recovery.
    /// </summary>
    public void MarkFailed(Guid attemptId)
    {
        ValidateId(attemptId);
        WithLock(() =>
        {
            var state = ReadState(attemptId);
            if (state.Phase == UpdateAttemptPhase.Failed) return;
            if (state.Phase != UpdateAttemptPhase.Downloading &&
                state.Phase != UpdateAttemptPhase.Ready &&
                state.Phase != UpdateAttemptPhase.Installing)
                throw new InvalidOperationException($"Attempt {attemptId} cannot be failed from phase {state.Phase}.");
            state.Phase = UpdateAttemptPhase.Failed;
            state.Status = state.SnapshotPath == null
                ? DurableUpdateAttemptStatus.Pending
                : DurableUpdateAttemptStatus.SnapshotBound;
            WriteState(StatePath(attemptId), state);
        });
    }

    /// <summary>
    /// Closes a still-verifying attempt as rolled back without requiring a recovery claim.
    /// Only safe when the calling process is demonstrably the pre-update version (the files
    /// on disk have already been restored), e.g. during startup recovery after an interrupted
    /// rollback. Returns <c>false</c> when the attempt already ended.
    /// </summary>
    public bool FinalizeRolledBack(Guid attemptId)
    {
        ValidateId(attemptId);
        return WithLock(() =>
        {
            var state = ReadState(attemptId);
            if (state.Phase == UpdateAttemptPhase.RolledBack ||
                state.Status == DurableUpdateAttemptStatus.RecoveryCompleted)
                return false;
            RequirePhase(state, UpdateAttemptPhase.Verifying);
            state.Phase = UpdateAttemptPhase.RolledBack;
            state.Status = DurableUpdateAttemptStatus.RecoveryCompleted;
            WriteState(StatePath(attemptId), state);
            return true;
        });
    }

    /// <summary>
    /// Deletes the attempt's snapshot directory, package directory and manifest artifacts.
    /// Call after the attempt reached a terminal phase and its artifacts are no longer needed.
    /// Deletion failures are logged, never thrown.
    /// </summary>
    public void CleanupAttemptArtifacts(DurableUpdateAttemptRecord record)
    {
        if (record == null) throw new ArgumentNullException(nameof(record));
        TryDeleteDirectory(record.SnapshotPath);
        TryDeleteDirectory(record.PackageDirectory);
        try
        {
            var manifestPath = DurableUpdateSnapshotManifest.ManifestPath(_installPath, record.AttemptId);
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
            var postInstallPath = PostInstallPathsManifest.PathFor(_installPath, record.AttemptId);
            if (File.Exists(postInstallPath)) File.Delete(postInstallPath);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DurableUpdateAttemptStore: failed to delete attempt artifacts for {record.AttemptId}: {ex.Message}");
        }

        // Terminal journals carry no recovery value: delete them so the attempts directory
        // cannot grow unbounded and a restored previous-version binary (which may predate
        // the newest journal format) never trips over leftover records. Non-terminal
        // attempts keep their journal — recovery may still need it.
        //
        // The caller's record is frequently stale (the phase advanced through CAS after
        // it was read — e.g. a Verifying record handed to MarkCommitted/MarkRolledBack
        // just before this call), so the terminal decision reads the on-disk phase; a
        // missing or unreadable journal falls back to the caller's view.
        if (IsTerminalOnDisk(record) ||
            record.Phase is UpdateAttemptPhase.Committed or UpdateAttemptPhase.RolledBack or UpdateAttemptPhase.Failed)
        {
            FileSystem.FileCleanup.TryDeleteFile(StatePath(record.AttemptId), "DurableUpdateAttemptStore");
            FileSystem.FileCleanup.TryDeleteFile(CreationPath(record.AttemptId), "DurableUpdateAttemptStore");
        }
    }

    /// <summary>Whether the attempt's journal on disk records a terminal phase.</summary>
    private bool IsTerminalOnDisk(DurableUpdateAttemptRecord record)
    {
        try
        {
            return ReadState(record.AttemptId).Phase
                is UpdateAttemptPhase.Committed or UpdateAttemptPhase.RolledBack or UpdateAttemptPhase.Failed;
        }
        catch (Exception ex)
        {
            // The journal is gone (already cleaned) or unreadable — TryDeleteFile
            // tolerates missing files either way.
            GeneralTracer.Warn($"DurableUpdateAttemptStore: journal cleanup could not re-read attempt {record.AttemptId}: {ex.Message}");
            return false;
        }
    }

    private static void TryDeleteDirectory(string? path)
        => FileSystem.FileCleanup.TryDeleteDirectory(path, "DurableUpdateAttemptStore");

    /// <summary>
    /// Finds the attempt currently driving an update (<see cref="UpdateAttemptPhase.Downloading"/>
    /// through <see cref="UpdateAttemptPhase.Verifying"/>), if any. Corrupt journal files are
    /// skipped with a warning so a single damaged record cannot block startup recovery.
    /// </summary>
    public DurableUpdateAttemptRecord? FindActiveAttempt() => FindActiveAttemptUnlocked();

    private DurableUpdateAttemptRecord? FindActiveAttemptUnlocked()
    {
        if (!Directory.Exists(_directory)) return null;
        DurableUpdateAttemptRecord? active = null;
        var newest = DateTime.MinValue;
        foreach (var path in Directory.GetFiles(_directory, "*.state", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(name, "N", out var id))
            {
                GeneralTracer.Warn($"DurableUpdateAttemptStore: ignoring invalid journal filename '{Path.GetFileName(path)}'.");
                continue;
            }
            AttemptState state;
            try
            {
                state = ReadStateFile(path, id);
            }
            catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException)
            {
                GeneralTracer.Warn($"DurableUpdateAttemptStore: skipping unreadable journal '{Path.GetFileName(path)}': {ex.Message}");
                continue;
            }
            if (state.Phase < UpdateAttemptPhase.Downloading || state.Phase > UpdateAttemptPhase.Verifying)
                continue;
            var modified = File.GetLastWriteTimeUtc(path);
            if (active == null || modified >= newest)
            {
                newest = modified;
                active = ToRecord(state);
            }
        }
        return active;
    }

    internal static TResult WithBackupRetentionLock<TResult>(
        string installPath,
        Func<IReadOnlyCollection<string>, TResult> action)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        var store = new DurableUpdateAttemptStore(installPath);
        using (AcquireLock(store._installPath))
        {
            if (!Directory.Exists(store._directory))
                return action(Array.Empty<string>());

            var pinned = new List<string>();
            foreach (var path in Directory.GetFiles(store._directory, "*.state", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!Guid.TryParseExact(name, "N", out var id))
                    throw new InvalidDataException($"Invalid update attempt journal filename: {Path.GetFileName(path)}");
                var state = ReadStateFile(path, id);
                if (state.Status == DurableUpdateAttemptStatus.SnapshotReserved ||
                    state.Status == DurableUpdateAttemptStatus.SnapshotBound)
                {
                    if (state.SnapshotPath == null)
                        throw new InvalidDataException($"Attempt {state.AttemptId} is missing its pinned snapshot path.");
                    pinned.Add(state.SnapshotPath);
                }
            }
            return action(pinned);
        }
    }

    private string StatePath(Guid id) => Path.Combine(_directory, id.ToString("N") + ".state");
    private string CreationPath(Guid id) => Path.Combine(_directory, id.ToString("N") + ".created");

    private string ValidateSnapshotPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A snapshot path is required.", nameof(path));
        var fullPath = Path.GetFullPath(path);
        var backupRoot = Path.GetFullPath(Path.Combine(_installPath, GeneralUpdate.Core.FileSystem.StorageManager.BackupRootDirectory));
        var pathComparison = Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!PathEquals(Path.GetDirectoryName(fullPath)!, backupRoot) ||
            !Path.GetFileName(fullPath).StartsWith("backup-", pathComparison))
            throw new ArgumentException("The snapshot must be a direct backup-{name} child of the installation backup directory.", nameof(path));
        DurableUpdateSnapshotManifest.EnsureNoReparsePointsInExistingPath(Path.GetDirectoryName(fullPath)!);
        return fullPath;
    }

    private void WithLock(Action action) => WithLock(() => { action(); return true; });

    private TResult WithLock<TResult>(Func<TResult> action)
    {
        DurableUpdateSnapshotManifest.EnsureNoReparsePointsInExistingPath(_installPath);
        DurableUpdateSnapshotManifest.EnsureNoReparsePointsInExistingPath(_directory);
        Directory.CreateDirectory(_directory);
        DurableUpdateSnapshotManifest.EnsureNoReparsePointsInPath(_directory);
        using (AcquireLock(_installPath))
            return action();
    }

    private const string LockFileName = ".journal.lock";

    /// <summary>
    /// Acquires the cross-process journal lock. A named <see cref="Mutex"/> was used
    /// previously, but named mutexes on Unix are process-local only (.NET), so the
    /// lock silently did not serialize concurrent recoveries on Linux/macOS and was
    /// also scoped per Windows session without a "Global\" prefix. An exclusive
    /// <see cref="FileStream"/> lock is enforced by every OS and survives process
    /// termination (the OS closes the handle).
    /// </summary>
    private static IDisposable AcquireLock(string installPath)
    {
        // Keep the lock file in the backup root rather than inside the .attempts
        // journal directory: retention-only callers must not create .attempts when
        // no attempt has ever existed (it is treated as metadata to preserve).
        var directory = Path.Combine(Path.GetFullPath(installPath),
            GeneralUpdate.Core.FileSystem.StorageManager.BackupRootDirectory);
        Directory.CreateDirectory(directory);
        var lockPath = Path.Combine(directory, LockFileName);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            FileStream? stream = null;
            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return new FileLock(stream);
            }
            catch (IOException)
            {
                stream?.Dispose();
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for the update-attempt journal lock.");
                Thread.Sleep(10);
            }
        }
    }

    private sealed class FileLock : IDisposable
    {
        private FileStream? _stream;
        private bool _disposed;

        public FileLock(FileStream stream) => _stream = stream;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Disposing/closing the handle releases the OS lock on every platform.
            _stream?.Dispose();
            _stream = null;
        }
    }

    private AttemptState ReadState(Guid id) => ReadStateFile(StatePath(id), id);

    private static AttemptState ReadStateFile(string path, Guid? expectedId = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Durable update attempt was not found.", path);
        try
        {
            DurableUpdateSnapshotManifest.RejectReparsePointIfPresent(path);
            var fileBytes = File.ReadAllBytes(path);
            DurableUpdateSnapshotManifest.RejectReparsePoint(path);
            if (fileBytes.Length < 36) throw new InvalidDataException("Truncated update attempt journal.");
            var payloadLength = fileBytes.Length - 32;
            var payload = new byte[payloadLength];
            var storedHash = new byte[32];
            Buffer.BlockCopy(fileBytes, 0, payload, 0, payloadLength);
            Buffer.BlockCopy(fileBytes, payloadLength, storedHash, 0, storedHash.Length);
            byte[] actualHash;
            using (var sha = SHA256.Create()) actualHash = sha.ComputeHash(payload);
            if (!storedHash.SequenceEqual(actualHash))
                throw new InvalidDataException("Update attempt journal checksum mismatch.");

            using var stream = new MemoryStream(payload, writable: false);
            using var reader = new BinaryReader(stream);
            var journalVersion = reader.ReadInt32();
            if (journalVersion < LegacyFormatVersion || journalVersion > FormatVersion)
                throw new InvalidDataException("Unsupported update attempt journal format.");
            var idBytes = reader.ReadBytes(16);
            if (idBytes.Length != 16) throw new InvalidDataException("Truncated update attempt identifier.");
            var id = new Guid(idBytes);
            if (expectedId.HasValue && id != expectedId.Value)
                throw new InvalidDataException("Update attempt identifier does not match its journal filename.");
            var status = (DurableUpdateAttemptStatus)reader.ReadInt32();
            if (!Enum.IsDefined(typeof(DurableUpdateAttemptStatus), status))
                throw new InvalidDataException("Invalid update attempt status.");
            var fence = reader.ReadInt64();
            if (fence < 0) throw new InvalidDataException("Invalid recovery fence.");
            var hasClaim = reader.ReadBoolean();
            Guid? claimId = null;
            if (hasClaim)
            {
                var claimBytes = reader.ReadBytes(16);
                if (claimBytes.Length != 16) throw new InvalidDataException("Truncated recovery claim.");
                claimId = new Guid(claimBytes);
            }
            var hasSnapshot = reader.ReadBoolean();
            var snapshotPath = hasSnapshot ? reader.ReadString() : null;
            string? snapshotManifestHash = null;
            if (journalVersion >= SnapshotIdentityFormatVersion && reader.ReadBoolean())
            {
                snapshotManifestHash = reader.ReadString();
                if (snapshotManifestHash.Length != 64 ||
                    snapshotManifestHash.Any(character => !((character >= '0' && character <= '9') ||
                                                            (character >= 'A' && character <= 'F'))))
                    throw new InvalidDataException("Invalid update attempt snapshot manifest identity.");
            }
            var phase = UpdateAttemptPhase.NotStarted;
            string? targetVersion = null;
            string? packageDirectory = null;
            long verificationDeadlineTicks = 0;
            string? postInstallPathsHash = null;
            int launcherPid = 0;
            bool isForcibly = false;
            int reportRecordId = 0;
            int reportRecordType = 0;
            long ownerStartTimeTicks = 0;
            if (journalVersion >= PhaseFormatVersion)
            {
                phase = (UpdateAttemptPhase)reader.ReadInt32();
                if (!Enum.IsDefined(typeof(UpdateAttemptPhase), phase))
                    throw new InvalidDataException("Invalid update attempt phase.");
                if (reader.ReadBoolean()) targetVersion = reader.ReadString();
                if (reader.ReadBoolean()) packageDirectory = reader.ReadString();
                verificationDeadlineTicks = reader.ReadInt64();
                if (reader.ReadBoolean())
                {
                    postInstallPathsHash = reader.ReadString();
                    if (postInstallPathsHash.Length != 64 ||
                        postInstallPathsHash.Any(character => !((character >= '0' && character <= '9') ||
                                                                (character >= 'A' && character <= 'F'))))
                        throw new InvalidDataException("Invalid post-install path inventory identity.");
                }
                launcherPid = reader.ReadInt32();
                isForcibly = reader.ReadBoolean();
                reportRecordId = reader.ReadInt32();
                reportRecordType = reader.ReadInt32();
                if (journalVersion >= FormatVersion)
                    ownerStartTimeTicks = reader.ReadInt64();
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected trailing update attempt data.");
            if ((status == DurableUpdateAttemptStatus.Pending) != (snapshotPath == null))
                throw new InvalidDataException("Update attempt snapshot state is inconsistent.");
            if ((fence == 0) != !claimId.HasValue)
                throw new InvalidDataException("Update attempt recovery claim state is inconsistent.");
            return new AttemptState(id)
            {
                Status = status,
                Fence = fence,
                ClaimId = claimId,
                SnapshotPath = snapshotPath,
                SnapshotManifestHash = snapshotManifestHash,
                JournalVersion = journalVersion,
                Phase = phase,
                TargetVersion = targetVersion,
                PackageDirectory = packageDirectory,
                VerificationDeadlineTicks = verificationDeadlineTicks,
                PostInstallPathsHash = postInstallPathsHash,
                LauncherPid = launcherPid,
                IsForcibly = isForcibly,
                ReportRecordId = reportRecordId,
                ReportRecordType = reportRecordType,
                OwnerStartTimeTicks = ownerStartTimeTicks
            };
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated update attempt journal.", ex);
        }
    }

    private static void WriteState(string path, AttemptState state)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            byte[] payload;
            using (var memory = new MemoryStream())
            {
                using (var writer = new BinaryWriter(memory, System.Text.Encoding.UTF8, true))
                {
                    writer.Write(state.JournalVersion);
                    writer.Write(state.AttemptId.ToByteArray());
                    writer.Write((int)state.Status);
                    writer.Write(state.Fence);
                    writer.Write(state.ClaimId.HasValue);
                    if (state.ClaimId.HasValue) writer.Write(state.ClaimId.Value.ToByteArray());
                    writer.Write(state.SnapshotPath != null);
                    if (state.SnapshotPath != null) writer.Write(state.SnapshotPath);
                    if (state.JournalVersion >= SnapshotIdentityFormatVersion)
                    {
                        writer.Write(state.SnapshotManifestHash != null);
                        if (state.SnapshotManifestHash != null) writer.Write(state.SnapshotManifestHash);
                    }
                    if (state.JournalVersion >= PhaseFormatVersion)
                    {
                        writer.Write((int)state.Phase);
                        writer.Write(state.TargetVersion != null);
                        if (state.TargetVersion != null) writer.Write(state.TargetVersion);
                        writer.Write(state.PackageDirectory != null);
                        if (state.PackageDirectory != null) writer.Write(state.PackageDirectory);
                        writer.Write(state.VerificationDeadlineTicks);
                        writer.Write(state.PostInstallPathsHash != null);
                        if (state.PostInstallPathsHash != null) writer.Write(state.PostInstallPathsHash);
                        writer.Write(state.LauncherPid);
                        writer.Write(state.IsForcibly);
                        writer.Write(state.ReportRecordId);
                        writer.Write(state.ReportRecordType);
                    }
                    if (state.JournalVersion >= FormatVersion)
                        writer.Write(state.OwnerStartTimeTicks);
                    writer.Flush();
                }
                payload = memory.ToArray();
            }

            byte[] hash;
            using (var sha = SHA256.Create()) hash = sha.ComputeHash(payload);
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Write(hash, 0, hash.Length);
                stream.Flush(true);
            }
            DurableUpdateSnapshotManifest.RejectReparsePointIfPresent(path);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void RequireStatus(AttemptState state, DurableUpdateAttemptStatus status)
    {
        if (state.Status != status)
            throw new InvalidOperationException($"Attempt {state.AttemptId} is {state.Status}, expected {status}.");
    }

    private static void RequirePhase(AttemptState state, UpdateAttemptPhase phase)
    {
        if (state.Phase != phase)
            throw new InvalidOperationException($"Attempt {state.AttemptId} is in phase {state.Phase}, expected {phase}.");
    }

    private static DurableUpdateAttemptRecord ToRecord(AttemptState state) =>
        new(state.AttemptId, state.Status, state.SnapshotPath, state.Fence, state.ClaimId, state.SnapshotManifestHash,
            state.Phase, state.TargetVersion, state.PackageDirectory, state.VerificationDeadlineTicks,
            state.PostInstallPathsHash, state.LauncherPid, state.IsForcibly,
            state.ReportRecordId, state.ReportRecordType, state.OwnerStartTimeTicks);

    internal static bool PathsEqual(string left, string right) =>
        string.Equals(NormalizePathForCompare(left), NormalizePathForCompare(right),
            Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Full path with any trailing directory separator removed, so a BaseDirectory-style
    /// value ("C:\app\") compares equal to the same path recorded without one ("C:\app").
    /// Multi-target safe (TrimEndingDirectorySeparator needs net6.0+).
    /// </summary>
    private static string NormalizePathForCompare(string path)
    {
        var full = Path.GetFullPath(path);
        var trimmed = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? full : trimmed;
    }

    private static bool PathEquals(string left, string right) => PathsEqual(left, right);

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("A non-empty update attempt ID is required.", nameof(id));
    }

    private sealed class AttemptState
    {
        public AttemptState(Guid attemptId) => AttemptId = attemptId;
        public Guid AttemptId { get; }
        public DurableUpdateAttemptStatus Status { get; set; } = DurableUpdateAttemptStatus.Pending;
        public string? SnapshotPath { get; set; }
        public string? SnapshotManifestHash { get; set; }
        public long Fence { get; set; }
        public Guid? ClaimId { get; set; }
        public int JournalVersion { get; set; } = FormatVersion;
        public UpdateAttemptPhase Phase { get; set; } = UpdateAttemptPhase.NotStarted;
        public string? TargetVersion { get; set; }
        public string? PackageDirectory { get; set; }
        public long VerificationDeadlineTicks { get; set; }
        public string? PostInstallPathsHash { get; set; }
        public int LauncherPid { get; set; }
        public bool IsForcibly { get; set; }
        public int ReportRecordId { get; set; }
        public int ReportRecordType { get; set; }

        /// <summary>UTC ticks of the owner process's start time (0 = unknown/legacy record).</summary>
        public long OwnerStartTimeTicks { get; set; }
    }
}

public enum DurableUpdateAttemptStatus
{
    Pending = 0,
    SnapshotReserved = 1,
    SnapshotBound = 2,
    HealthyConfirmed = 3,
    RecoveryCompleted = 4
}

public enum DurableUpdateAttemptCompletion
{
    HealthyConfirmed = 1,
    RecoveryCompleted = 2
}

public sealed class DurableUpdateAttemptRecord
{
    internal DurableUpdateAttemptRecord(Guid attemptId, DurableUpdateAttemptStatus status, string? snapshotPath, long fence,
        Guid? claimId, string? snapshotManifestHash,
        UpdateAttemptPhase phase = UpdateAttemptPhase.NotStarted,
        string? targetVersion = null,
        string? packageDirectory = null,
        long verificationDeadlineTicks = 0,
        string? postInstallPathsHash = null,
        int launcherPid = 0,
        bool isForcibly = false,
        int reportRecordId = 0,
        int reportRecordType = 0,
        long ownerStartUtcTicks = 0)
    {
        AttemptId = attemptId;
        Status = status;
        SnapshotPath = snapshotPath;
        Fence = fence;
        ClaimId = claimId;
        SnapshotManifestHash = snapshotManifestHash;
        Phase = phase;
        TargetVersion = targetVersion;
        PackageDirectory = packageDirectory;
        VerificationDeadline = new DateTime(verificationDeadlineTicks, DateTimeKind.Utc);
        PostInstallPathsHash = postInstallPathsHash;
        LauncherPid = launcherPid;
        IsForcibly = isForcibly;
        ReportRecordId = reportRecordId;
        ReportRecordType = reportRecordType;
        OwnerStartTimeUtcTicks = ownerStartUtcTicks;
    }

    public Guid AttemptId { get; }
    public DurableUpdateAttemptStatus Status { get; }
    public string? SnapshotPath { get; }
    public long Fence { get; }
    public Guid? ClaimId { get; }
    public string? SnapshotManifestHash { get; }

    /// <summary>Core-managed lifecycle phase; <see cref="UpdateAttemptPhase.NotStarted"/> for legacy records.</summary>
    public UpdateAttemptPhase Phase { get; }

    /// <summary>The version this attempt updates the main application to (set from <see cref="UpdateAttemptPhase.Downloading"/> on).</summary>
    public string? TargetVersion { get; }

    /// <summary>Directory holding this attempt's downloaded packages (set from <see cref="UpdateAttemptPhase.Downloading"/> on).</summary>
    public string? PackageDirectory { get; }

    /// <summary>UTC deadline after which an unconfirmed <see cref="UpdateAttemptPhase.Verifying"/> attempt is rolled back; <see cref="DateTime.MinValue"/> when not verifying.</summary>
    public DateTime VerificationDeadline { get; }

    /// <summary>SHA-256 identity of the post-install path inventory used for exact rollback; null until recorded.</summary>
    public string? PostInstallPathsHash { get; }

    /// <summary>Process ID of the application that claimed the install (0 when unknown).</summary>
    public int LauncherPid { get; }

    /// <summary>
    /// UTC ticks of the recorded launcher's process start time (0 = unknown/legacy record).
    /// Lets callers tell a recycled pid from the original owner without journal access.
    /// </summary>
    public long OwnerStartTimeUtcTicks { get; }

    /// <summary>Whether the server marked this update as forced.</summary>
    public bool IsForcibly { get; }

    /// <summary>Update record to report against when the attempt concludes (0 = unknown).</summary>
    public int ReportRecordId { get; }

    /// <summary>Record type for <see cref="ReportRecordId"/> (0 = unknown).</summary>
    public int ReportRecordType { get; }
}

public sealed class DurableUpdateAttemptClaim
{
    internal DurableUpdateAttemptClaim(Guid attemptId, long fence, Guid claimId)
    {
        AttemptId = attemptId;
        Fence = fence;
        ClaimId = claimId;
    }

    public Guid AttemptId { get; }
    public long Fence { get; }
    public Guid ClaimId { get; }
}
