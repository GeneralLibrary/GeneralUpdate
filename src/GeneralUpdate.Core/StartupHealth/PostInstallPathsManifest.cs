using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GeneralUpdate.Core.StartupHealth;

/// <summary>
/// Path inventory of the installation directory recorded right after packages were applied.
/// Rollback uses it to remove files the new version introduced, so a restored snapshot does
/// not leave stragglers behind. Stored as one relative '/'-separated path per line; the
/// attempt journal keeps the SHA-256 identity of the inventory file.
/// </summary>
internal static class PostInstallPathsManifest
{
    public static string PathFor(string installPath, Guid attemptId) =>
        Path.Combine(DurableUpdateAttemptStore.GetDirectory(installPath), attemptId.ToString("N") + ".postinstall");

    /// <summary>
    /// Captures the relative paths of everything under <paramref name="installDirectory"/>
    /// and publishes the inventory atomically. Returns its SHA-256 identity for the journal.
    /// </summary>
    public static string CreateAndPublish(string installPath, Guid attemptId, string installDirectory)
    {
        var root = Path.GetFullPath(installDirectory);
        var paths = new List<string>();
        Capture(root, string.Empty, paths);
        paths.Sort(StringComparer.Ordinal);

        var builder = new StringBuilder();
        foreach (var path in paths)
            builder.Append(path).Append('\n');
        var bytes = Encoding.UTF8.GetBytes(builder.ToString());
        string hash;
        using (var sha = SHA256.Create())
            hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty);

        var target = PathFor(installPath, attemptId);
        var directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(temporary, target);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return hash;
    }

    /// <summary>
    /// Reads the inventory and verifies its identity against <paramref name="expectedHash"/>.
    /// </summary>
    public static IReadOnlyList<string> Read(string installPath, Guid attemptId, string? expectedHash)
    {
        var path = PathFor(installPath, attemptId);
        if (!File.Exists(path)) return Array.Empty<string>();
        var bytes = File.ReadAllBytes(path);
        if (!string.IsNullOrEmpty(expectedHash))
        {
            string actual;
            using (var sha = SHA256.Create())
                actual = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty);
            if (!string.Equals(actual, expectedHash, StringComparison.Ordinal))
                throw new InvalidDataException("The post-install path inventory does not match its journal identity.");
        }

        var paths = new List<string>();
        var text = Encoding.UTF8.GetString(bytes);
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0) continue;
            ValidateRelativePath(trimmed);
            paths.Add(trimmed);
        }
        return paths;
    }

    /// <summary>Subtrees excluded from the inventory: update infrastructure and logs must
    /// never be pruned by a rollback (the snapshot/journal live under ".backups").</summary>
    private static readonly string[] ExcludedDirectories =
    {
        GeneralUpdate.Core.FileSystem.StorageManager.BackupRootDirectory, // ".backups"
        "Logs",
    };

    private static bool IsExcluded(string relativeDirectory) =>
        ExcludedDirectories.Any(excluded =>
            relativeDirectory.Equals(excluded, StringComparison.OrdinalIgnoreCase) ||
            relativeDirectory.StartsWith(excluded + "/", StringComparison.OrdinalIgnoreCase));

    private static void Capture(string directory, string relativeDirectory, List<string> paths)
    {
        foreach (var entry in Directory.GetFileSystemEntries(directory))
        {
            var name = Path.GetFileName(entry);
            var relativePath = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                if (IsExcluded(relativePath)) continue;
                // Only files are inventoried: a rollback removes files, and an
                // introduced empty directory is harmless. This also keeps the
                // snapshot diff strictly file-based.
                Capture(entry, relativePath, paths);
            }
            else
            {
                paths.Add(relativePath);
            }
        }
    }

    private static void ValidateRelativePath(string path)
    {
        if (path.StartsWith("/", StringComparison.Ordinal) ||
            path.IndexOf("..", StringComparison.Ordinal) >= 0 ||
            path.IndexOf(':') >= 0)
            throw new InvalidDataException($"The post-install path inventory contains an unsafe path: {path}");
    }
}
