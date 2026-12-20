using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GeneralUpdate.Core.FileSystem;

/// <summary>
/// Computes the stable short identifier for an installation root. Shared by the IPC scope
/// and the persistent state directory so per-installation artifacts stay isolated when
/// several products (or copies of one product) live on the same machine.
/// </summary>
internal static class InstallScope
{
    /// <summary>
    /// Returns the 16-hex-character scope derived from the full installation path.
    /// The identity is the lowercased, separator-trimmed full path; only the first
    /// 8 bytes of its SHA-256 digest are used, matching the IPC scope convention.
    /// </summary>
    public static string Compute(string installPath)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            throw new ArgumentException("An installation path is required.", nameof(installPath));

        var identity = Path.GetFullPath(installPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
        byte[] hash;
        using (var sha = SHA256.Create())
            hash = sha.ComputeHash(Encoding.UTF8.GetBytes(identity));
        return BitConverter.ToString(hash, 0, 8).Replace("-", string.Empty).ToLowerInvariant();
    }
}
