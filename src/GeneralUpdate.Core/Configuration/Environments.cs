using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GeneralUpdate.Core.Ipc;

namespace GeneralUpdate.Core.Configuration;

/// <summary>
/// Secure IPC environment variable provider.
/// AES-encrypted temp files in a dedicated subdirectory, auto-deleted after read.
/// </summary>
public static class Environments
{
    // Fixed key/IV derived from a constant — not crypto-grade, but sufficient for
    // ephemeral IPC where the file lives < 1 second and is in a per-user directory.
    private static readonly byte[] _aesKey = SHA256.Create()
        .ComputeHash(Encoding.UTF8.GetBytes("GeneralUpdate.IPC.EnvironmentProvider.v1"));
    private static readonly byte[] _aesIV = new byte[16] { 0x47, 0x55, 0x50, 0x44, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };

    /// <summary>
    /// Allowed characters for IPC key names: alphanumeric, underscore, hyphen, dot.
    /// </summary>
    private static readonly char[] KeyAllowedChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-.".ToCharArray();

    private static string IpcDir(string? scope)
        => string.IsNullOrWhiteSpace(scope)
            ? IpcScope.LegacyDirectory
            : IpcScope.ForInstall(scope);

    public static void SetEnvironmentVariable(string key, string value)
        => SetEnvironmentVariable(key, value, null);

    /// <summary>
    /// Writes a key/value IPC file in the directory scoped to <paramref name="installPath"/>,
    /// isolating per-installation state (such as the failed-version marker) from
    /// other products and copies on the same machine.
    /// </summary>
    public static void SetEnvironmentVariable(string key, string value, string? installPath)
    {
        ValidateKey(key);
        var filePath = Path.Combine(IpcDir(installPath), $"{key}.enc");
        var plainBytes = Encoding.UTF8.GetBytes(value);
        IpcEncryption.EncryptToFile(plainBytes, filePath, _aesKey, _aesIV);
    }

    public static string GetEnvironmentVariable(string key)
        => GetEnvironmentVariable(key, null);

    /// <summary>
    /// Reads and consumes a key/value IPC file from the installation-scoped directory.
    /// </summary>
    public static string GetEnvironmentVariable(string key, string? installPath)
    {
        ValidateKey(key);
        var scopedFile = Path.Combine(IpcDir(installPath), $"{key}.enc");
        var plainBytes = IpcEncryption.DecryptFromFile(scopedFile, _aesKey, _aesIV);
        if (plainBytes != null) return Encoding.UTF8.GetString(plainBytes);

        // One-time migration from the legacy machine-wide location so existing
        // markers are not stranded after an upgrade.
        if (!string.IsNullOrWhiteSpace(installPath))
        {
            var legacyFile = Path.Combine(IpcScope.LegacyDirectory, $"{key}.enc");
            var legacy = IpcEncryption.DecryptFromFile(legacyFile, _aesKey, _aesIV);
            if (legacy != null) return Encoding.UTF8.GetString(legacy);
        }
        return string.Empty;
    }

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("IPC key must not be null or whitespace.", nameof(key));
        if (key.Any(c => !KeyAllowedChars.Contains(c)))
            throw new ArgumentException(
                $"IPC key '{key}' contains invalid characters. Only alphanumeric, underscore, hyphen, and dot are allowed.",
                nameof(key));
    }
}
