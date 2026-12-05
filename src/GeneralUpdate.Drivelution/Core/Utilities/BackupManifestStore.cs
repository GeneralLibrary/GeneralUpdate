using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeneralUpdate.Drivelution.Abstractions.Models;

namespace GeneralUpdate.Drivelution.Core.Utilities;

/// <summary>
/// AOT-friendly (source-generated) JSON serializer context for backup manifests and install state.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(BackupManifest))]
[JsonSerializable(typeof(List<BackupManifest>))]
[JsonSerializable(typeof(InstallState))]
internal sealed partial class DrivelutionJsonContext : JsonSerializerContext;

/// <summary>
/// Reads and writes <see cref="BackupManifest"/> files, lists backups under a root, and purges old ones.
/// A backup is recognized by the presence of <see cref="BackupManifest.ManifestFileName"/> in its directory;
/// directories without a manifest are never touched by purge operations. A backup that a running
/// update still depends on (<see cref="Pin"/>) is not purged either.
/// </summary>
public static class BackupManifestStore
{
    /// <summary>
    /// The backups a running update may still roll back to: canonical directory → number of
    /// owners. Process-wide, because the parallel updates that contend for a root share it.
    /// </summary>
    private static readonly ConcurrentDictionary<string, int> InUse =
        new(StringComparer.FromComparison(BackupPaths.Comparison));

    /// <summary>
    /// Keeps a backup from being purged while a running update may still roll back to it. Dispose
    /// the returned handle when the update has ended.
    /// </summary>
    /// <param name="backupDirectory">The backup directory.</param>
    /// <returns>The handle that ends the protection.</returns>
    public static IDisposable Pin(string backupDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectory);

        var key = BackupPaths.Canonicalize(backupDirectory);
        InUse.AddOrUpdate(key, 1, static (_, owners) => owners + 1);
        return new BackupPin(key);
    }

    /// <summary>
    /// Whether a <see cref="Pin"/> is currently held for the backup directory.
    /// </summary>
    public static bool IsPinned(string backupDirectory) =>
        InUse.ContainsKey(BackupPaths.Canonicalize(backupDirectory));

    private static void Release(string key)
    {
        while (InUse.TryGetValue(key, out var owners))
        {
            // Each step is conditional on the count it read, so concurrent holders cannot race.
            if (owners <= 1)
            {
                if (InUse.TryRemove(new KeyValuePair<string, int>(key, owners)))
                    break;
            }
            else if (InUse.TryUpdate(key, owners - 1, owners))
            {
                break;
            }
        }
    }

    private sealed class BackupPin(string key) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
                return;
            _released = true;
            Release(key);
        }
    }

    /// <summary>
    /// Writes a manifest into the backup directory.
    /// </summary>
    public static void Save(BackupManifest manifest, string backupDirectory)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        manifest.BackupDirectory = backupDirectory;
        Directory.CreateDirectory(backupDirectory);
        var path = Path.Combine(backupDirectory, BackupManifest.ManifestFileName);
        File.WriteAllText(path, JsonSerializer.Serialize(manifest, DrivelutionJsonContext.Default.BackupManifest));
    }

    /// <summary>
    /// Loads a manifest from a backup directory; returns null when the directory has no manifest.
    /// </summary>
    public static BackupManifest? Load(string backupDirectory)
    {
        var path = Path.Combine(backupDirectory, BackupManifest.ManifestFileName);
        if (!File.Exists(path))
            return null;

        try
        {
            var manifest = JsonSerializer.Deserialize(
                File.ReadAllText(path),
                DrivelutionJsonContext.Default.BackupManifest);

            if (manifest is not null)
                manifest.BackupDirectory = backupDirectory;

            return manifest;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"BackupManifestStore: failed to read manifest in '{backupDirectory}'. {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Lists all manifest-backed backups under <paramref name="backupRoot"/> (non-recursively),
    /// newest first.
    /// </summary>
    public static List<BackupManifest> List(string backupRoot)
    {
        var result = new List<BackupManifest>();

        if (string.IsNullOrWhiteSpace(backupRoot) || !Directory.Exists(backupRoot))
            return result;

        foreach (var dir in Directory.GetDirectories(backupRoot))
        {
            var manifest = Load(dir);
            if (manifest is not null)
                result.Add(manifest);
        }

        return result.OrderByDescending(m => m.CreatedAtUtc).ToList();
    }

    /// <summary>
    /// Deletes the oldest manifest-backed backups, keeping the most recent <paramref name="keep"/>.
    /// A backup that is pinned for a running update is left alone, whatever its age.
    /// Returns the number of deleted backups.
    /// </summary>
    public static int Purge(string backupRoot, int keep)
    {
        if (keep <= 0)
            throw new ArgumentOutOfRangeException(nameof(keep), "Must keep at least one backup.");

        var backups = List(backupRoot);
        var deleted = 0;

        foreach (var manifest in backups.Skip(keep))
        {
            if (IsPinned(manifest.BackupDirectory))
            {
                // The update that made it may still roll back to it; the next purge after that
                // update ends takes it.
                GeneralTracer.Info($"BackupManifestStore: keeping backup '{manifest.BackupDirectory}' ({manifest.DriverName}); a running update may still roll back to it.");
                continue;
            }

            try
            {
                if (Directory.Exists(manifest.BackupDirectory))
                {
                    Directory.Delete(manifest.BackupDirectory, recursive: true);
                    deleted++;
                    GeneralTracer.Info($"BackupManifestStore: purged old backup '{manifest.BackupDirectory}' ({manifest.DriverName}).");
                }
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"BackupManifestStore: failed to purge '{manifest.BackupDirectory}'. {ex.Message}");
            }
        }

        return deleted;
    }
}

/// <summary>
/// Reads and writes <see cref="InstallState"/> snapshots (install_state.json) inside backup
/// directories. Rollback uses them to target exactly the package that was installed.
/// </summary>
public static class InstallStateStore
{
    /// <summary>
    /// Writes an install state snapshot into the backup directory (best-effort: failures are
    /// logged and never break the install).
    /// </summary>
    public static void TrySave(InstallState state, string backupDirectory)
    {
        try
        {
            if (string.IsNullOrEmpty(backupDirectory) || !Directory.Exists(backupDirectory))
            {
                GeneralTracer.Warn("InstallStateStore: backup directory does not exist; install state not persisted.");
                return;
            }

            var path = Path.Combine(backupDirectory, InstallState.InstallStateFileName);
            File.WriteAllText(path, JsonSerializer.Serialize(state, DrivelutionJsonContext.Default.InstallState));
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"InstallStateStore: failed to persist install state. {ex.Message}");
        }
    }

    /// <summary>
    /// Loads the install state snapshot from a backup directory; null when absent.
    /// </summary>
    public static InstallState? Load(string backupDirectory)
    {
        var path = Path.Combine(backupDirectory, InstallState.InstallStateFileName);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), DrivelutionJsonContext.Default.InstallState);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"InstallStateStore: failed to read install state. {ex.Message}");
            return null;
        }
    }
}
