using System;
using System.IO;
using System.Security.Cryptography;

namespace GeneralUpdate.Core.Ipc;

/// <summary>
/// Shared AES encryption utilities for IPC.
/// Used by both <see cref="Environments"/> (key-value IPC) and
/// <see cref="EncryptedFileProcessContractProvider"/> (structured ProcessContract IPC).
/// </summary>
public static class IpcEncryption
{
    /// <summary>
    /// AES-CBC encrypt <paramref name="plainBytes"/> and write to <paramref name="filePath"/>.
    /// Uses <see cref="FileShare.Read"/> so that a concurrent receiver can begin reading
    /// before this writer closes the handle.
    /// </summary>
    public static void EncryptToFile(byte[] plainBytes, string filePath, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        using var encryptor = aes.CreateEncryptor();
        var cipher = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // Atomic publish: write a temp sibling and move it over the destination.
        // A concurrent reader can therefore only see "old complete file" or
        // "new complete file", never a half-written ciphertext.
        var tempPath = filePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(cipher, 0, cipher.Length);
                fs.Flush(true);
            }

            if (File.Exists(filePath))
            {
                File.SetAttributes(filePath, FileAttributes.Normal);
                File.Replace(tempPath, filePath, null);
            }
            else
            {
                File.Move(tempPath, filePath);
            }
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
            throw;
        }
    }

    /// <summary>
    /// Read, AES-CBC decrypt, and auto-delete the file at <paramref name="filePath"/>.
    /// Returns <c>null</c> if the file does not exist or cannot be accessed (e.g. locked
    /// by a concurrent process — common during parallel test execution).
    /// </summary>
    public static byte[]? DecryptFromFile(string filePath, byte[] key, byte[] iv)
    {
        if (!File.Exists(filePath)) return null;

        byte[] cipher;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            // Guard against files > 2 GB — IPC payloads should never be that large.
            if (fs.Length > int.MaxValue)
            {
                GeneralTracer.Warn($"IpcEncryption: '{filePath}' exceeds the 2 GB IPC payload guard, ignoring it.");
                return null;
            }
            cipher = new byte[(int)fs.Length];
            int offset = 0, remaining = cipher.Length;
            while (remaining > 0)
            {
                int n = fs.Read(cipher, offset, remaining);
                if (n == 0)
                {
                    // Empty/truncated file — leave it in place rather than consuming it.
                    GeneralTracer.Warn($"IpcEncryption: '{filePath}' was empty while being read; keeping it for a retry.");
                    return null;
                }
                offset += n;
                remaining -= n;
            }
        }
        catch (IOException ex)
        {
            // File is locked by another process (e.g. parallel test runs) — gracefully
            // treat as "no IPC data available" instead of crashing.
            GeneralTracer.Warn($"IpcEncryption: '{filePath}' is locked or unreadable, treating as no IPC data available. {ex.Message}");
            return null;
        }

        // Decrypt BEFORE deleting: a corrupt/partial ciphertext must not destroy the
        // contract (the sender may have crashed mid-write in older builds, and a
        // re-launched upgrade process needs another chance to read it).
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        byte[] plain;
        try
        {
            using var decryptor = aes.CreateDecryptor();
            plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
        }
        catch (CryptographicException ex)
        {
            GeneralTracer.Warn($"IpcEncryption: '{filePath}' could not be decrypted and has been kept: {ex.Message}");
            return null;
        }

        // Successfully consumed — one-shot delete.
        try { File.Delete(filePath); }
        catch (Exception ex)
        {
            GeneralTracer.Debug($"IpcEncryption: failed to delete consumed '{filePath}', it may be left behind. {ex.Message}");
        }
        return plain;
    }
}
