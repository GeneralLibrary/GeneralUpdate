#if NET8_0_OR_GREATER
using System;
using System.Security.Cryptography;
using System.Text;

namespace GeneralUpdate.Core.Security;

/// <summary>
/// Encrypts/decrypts update-package archive passwords for transport between the update
/// server and the client. The plaintext password never appears in API responses or in
/// the database — servers store the password encrypted under their own master key and
/// re-encrypt it per client (AppKey) before responding; clients decrypt with the
/// AppSecretKey they already hold.
/// </summary>
/// <remarks>
/// <para>
/// Wire format (identical to the GeneralSpace server implementation — must stay byte-compatible):
/// <code>
/// Base64( 0x01 ‖ 12B nonce ‖ AES-256-GCM ciphertext ‖ 16B tag )
/// key   = SHA256( UTF8("GeneralUpdate.PackagePassword.v1:" + secret) )
/// </code>
/// </para>
/// <para>
/// Compiled only for net8.0+ — <see cref="AesGcm"/> does not exist on netstandard2.0, so
/// the encrypted-password feature is not exposed there (plaintext-password archives still
/// work on every target via GeneralZip's own managed crypto).
/// </para>
/// </remarks>
public static class PackagePasswordCipher
{
    private const byte FormatVersion = 0x01;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const string KeyPurposePrefix = "GeneralUpdate.PackagePassword.v1:";

    /// <summary>
    /// Encrypts a plaintext archive password under the given secret
    /// (client-side: the AppSecretKey; server-side: its master key or a client AppKey).
    /// </summary>
    public static string Encrypt(string plainText, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(plainText);
        ArgumentException.ThrowIfNullOrEmpty(secret);

        var key = DeriveKey(secret);
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagSize];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plainBytes, cipher, tag);

        var payload = new byte[1 + NonceSize + cipher.Length + TagSize];
        payload[0] = FormatVersion;
        Buffer.BlockCopy(nonce, 0, payload, 1, NonceSize);
        Buffer.BlockCopy(cipher, 0, payload, 1 + NonceSize, cipher.Length);
        Buffer.BlockCopy(tag, 0, payload, 1 + NonceSize + cipher.Length, TagSize);
        return Convert.ToBase64String(payload);
    }

    /// <summary>
    /// Decrypts a server-issued encrypted archive password.
    /// </summary>
    /// <exception cref="CryptographicException">Tampered payload, wrong secret, or malformed ciphertext.</exception>
    /// <exception cref="FormatException">Payload is not valid Base64.</exception>
    public static string Decrypt(string cipherText, string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(cipherText);
        ArgumentException.ThrowIfNullOrEmpty(secret);

        var payload = Convert.FromBase64String(cipherText);
        if (payload.Length < 1 + NonceSize + TagSize)
            throw new CryptographicException("Package password payload is too short.");
        if (payload[0] != FormatVersion)
            throw new CryptographicException($"Unsupported package password format version: 0x{payload[0]:X2}.");

        var key = DeriveKey(secret);
        var nonce = payload.AsSpan(1, NonceSize);
        var cipher = payload.AsSpan(1 + NonceSize);
        var tag = cipher[^TagSize..];
        var plain = new byte[cipher.Length - TagSize];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Decrypt(nonce, cipher[..^TagSize], tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>Derives the 32-byte AES key from the shared secret.</summary>
    private static byte[] DeriveKey(string secret)
        => SHA256.HashData(Encoding.UTF8.GetBytes(KeyPurposePrefix + secret));
}
#endif
