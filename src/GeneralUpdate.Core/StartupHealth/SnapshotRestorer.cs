using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GeneralUpdate.Core.StartupHealth;

using Configuration;

/// <summary>
/// Shared snapshot restoration used by both recovery owners (the updater's guardian
/// and an application process performing startup recovery). Restores the pre-update
/// snapshot over the installation, removes every file the new version introduced
/// (post-install inventory minus the snapshot manifest), and records the
/// failed-version marker so the bad version is not reinstalled.
/// </summary>
/// <remarks>
/// Requires a prior <see cref="DurableUpdateAttemptStore.ClaimRecovery"/> so only the
/// recovery owner executes; the caller records <c>RolledBack</c> afterwards. When no
/// snapshot exists the restore degrades to reporting only — nothing can be restored.
/// </remarks>
internal static class SnapshotRestorer
{
    /// <summary>Subtrees never pruned during rollback: update infrastructure and logs.</summary>
    private static readonly string[] PrunedExcludedDirectories =
    {
        GeneralUpdate.Core.FileSystem.StorageManager.BackupRootDirectory, // ".backups"
        "Logs",
    };

    /// <summary>
    /// Restores the exact pre-update state for <paramref name="record"/>. Throws on
    /// restore failure — the caller preserves the scene; missing artifacts degrade to
    /// a restore-less rollback (reported, nothing overwritten).
    /// </summary>
    public static void RestoreExact(string installPath, DurableUpdateAttemptRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.SnapshotPath) || !Directory.Exists(record.SnapshotPath))
        {
            GeneralTracer.Warn("SnapshotRestorer: no snapshot available; skipping file restoration (the failure is reported only).");
            MarkFailedVersion(record, installPath);
            return;
        }

        GeneralTracer.Warn($"SnapshotRestorer: restoring snapshot {record.SnapshotPath} -> {installPath}");
        GeneralUpdate.Core.FileSystem.StorageManager.Restore(record.SnapshotPath, installPath);
        RemoveIntroducedFiles(installPath, record);
        MarkFailedVersion(record, installPath);
    }

    /// <summary>Writes the failed-version marker so a known-bad version is not reinstalled.</summary>
    private static void MarkFailedVersion(DurableUpdateAttemptRecord record, string installPath)
    {
        if (string.IsNullOrEmpty(record.TargetVersion)) return;
        Environments.SetEnvironmentVariable("UpgradeFail", record.TargetVersion, installPath);
    }

    /// <summary>
    /// Deletes files recorded by the post-install inventory that the snapshot does not
    /// contain. Directory entries are skipped (a removed empty directory is harmless),
    /// and update infrastructure subtrees are never pruned.
    /// </summary>
    private static void RemoveIntroducedFiles(string installPath, DurableUpdateAttemptRecord record)
    {
        if (string.IsNullOrEmpty(record.PostInstallPathsHash)) return;

        var snapshotPaths = new HashSet<string>(
            DurableUpdateSnapshotManifest.ReadPaths(installPath, record.AttemptId, record.SnapshotManifestHash ?? string.Empty),
            StringComparer.OrdinalIgnoreCase);
        var postPaths = PostInstallPathsManifest.Read(installPath, record.AttemptId, record.PostInstallPathsHash);
        foreach (var relative in postPaths)
        {
            if (snapshotPaths.Contains(relative)) continue;
            if (IsExcludedFromPruning(relative)) continue;
            var fullPath = Path.Combine(installPath, relative.Replace('/', Path.DirectorySeparatorChar));
            try
            {
                if (File.Exists(fullPath))
                {
                    File.SetAttributes(fullPath, FileAttributes.Normal);
                    File.Delete(fullPath);
                }
                // Directory entries were never captured (files only), so a directory
                // here cannot happen; keep the guard minimal anyway.
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"SnapshotRestorer: failed to remove the introduced path '{relative}': {ex.Message}");
            }
        }
    }

    private static bool IsExcludedFromPruning(string relativePath)
    {
        return PrunedExcludedDirectories.Any(excluded =>
            relativePath.Equals(excluded, StringComparison.OrdinalIgnoreCase) ||
            relativePath.StartsWith(excluded + "/", StringComparison.OrdinalIgnoreCase));
    }
}
