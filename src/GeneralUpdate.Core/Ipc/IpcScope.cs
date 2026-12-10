using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using GeneralUpdate.Core.Configuration;

namespace GeneralUpdate.Core.Ipc;

/// <summary>
/// Computes the per-installation IPC directory. A single machine-wide fixed
/// path let two installed products (or two copies of one product) overwrite
/// each other's process contract; scoping the directory by the installation
/// root isolates them while keeping sender and receiver in agreement.
/// </summary>
internal static class IpcScope
{
    private const string IpcRootName = "GeneralUpdate";
    private const string IpcLeafName = "ipc";

    /// <summary>The unscoped directory used by older builds (read once for migration).</summary>
    public static string LegacyDirectory { get; } =
        Path.Combine(Path.GetTempPath(), IpcRootName, IpcLeafName);

    /// <summary>Scoped IPC directory for a given installation root.</summary>
    public static string ForInstall(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            return LegacyDirectory;

        var identity = Path.GetFullPath(installPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
        byte[] hash;
        using (var sha = SHA256.Create())
            hash = sha.ComputeHash(Encoding.UTF8.GetBytes(identity));
        var scope = BitConverter.ToString(hash, 0, 8).Replace("-", string.Empty).ToLowerInvariant(); // 16 hex chars
        return Path.Combine(Path.GetTempPath(), IpcRootName, IpcLeafName, scope);
    }

    /// <summary>
    /// Discovers the installation scope for the currently running process by
    /// walking from <see cref="AppDomain.BaseDirectory"/> upward until a
    /// <c>generalupdate.manifest.json</c> is found. Falls back to the legacy
    /// global directory when no manifest can be located.
    /// </summary>
    public static string DiscoverForCurrentProcess()
    {
        var start = AppDomain.CurrentDomain.BaseDirectory;
        var current = new DirectoryInfo(start);
        while (current != null)
        {
            var manifest = Path.Combine(current.FullName, ManifestInfo.FileName);
            if (File.Exists(manifest))
                return ForInstall(current.FullName);
            current = current.Parent;
        }
        return LegacyDirectory;
    }
}
