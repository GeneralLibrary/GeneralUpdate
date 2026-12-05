using System.Security.Cryptography;
using GeneralUpdate.Core.Security;

namespace CoreTest.Security;

/// <summary>
/// Contract tests for the encrypted-package-password cipher. The wire format
/// (Base64(0x01 ‖ 12B nonce ‖ AES-256-GCM cipher ‖ 16B tag), key = SHA256("GeneralUpdate.PackagePassword.v1:" + secret))
/// must stay byte-compatible with the GeneralSpace server implementation.
/// </summary>
public class PackagePasswordCipherTests
{
    private const string Secret = "client-app-secret-key";
    private const string Password = "archive-pass-123";

    [Fact]
    public void EncryptDecrypt_RoundTrip()
    {
        var cipher = PackagePasswordCipher.Encrypt(Password, Secret);
        Assert.NotEqual(Password, cipher);

        var plain = PackagePasswordCipher.Decrypt(cipher, Secret);
        Assert.Equal(Password, plain);
    }

    [Fact]
    public void Encrypt_UnicodePassword_RoundTrip()
    {
        var cipher = PackagePasswordCipher.Encrypt("密码secret", Secret);
        Assert.Equal("密码secret", PackagePasswordCipher.Decrypt(cipher, Secret));
    }

    [Fact]
    public void Encrypt_SameInput_ProducesDifferentCiphertexts()
    {
        var a = PackagePasswordCipher.Encrypt(Password, Secret);
        var b = PackagePasswordCipher.Encrypt(Password, Secret);
        Assert.NotEqual(a, b); // random nonce
    }

    [Fact]
    public void Decrypt_WrongSecret_ThrowsCryptographicException()
    {
        var cipher = PackagePasswordCipher.Encrypt(Password, Secret);
        Assert.ThrowsAny<CryptographicException>(() => PackagePasswordCipher.Decrypt(cipher, "another-secret"));
    }

    [Fact]
    public void Decrypt_TamperedPayload_ThrowsCryptographicException()
    {
        var cipher = PackagePasswordCipher.Encrypt(Password, Secret);
        var bytes = Convert.FromBase64String(cipher);
        bytes[^1] ^= 0xFF; // flip a tag byte
        var tampered = Convert.ToBase64String(bytes);
        Assert.ThrowsAny<CryptographicException>(() => PackagePasswordCipher.Decrypt(tampered, Secret));
    }

    [Fact]
    public void Decrypt_UnknownFormatVersion_ThrowsCryptographicException()
    {
        var payload = new byte[1 + 12 + 16 + 16];
        payload[0] = 0x7F;
        var cipher = Convert.ToBase64String(payload);
        Assert.ThrowsAny<CryptographicException>(() => PackagePasswordCipher.Decrypt(cipher, Secret));
    }

    [Fact]
    public void Decrypt_ShortPayload_ThrowsCryptographicException()
    {
        var cipher = Convert.ToBase64String(new byte[] { 0x01, 0x02, 0x03 });
        Assert.ThrowsAny<CryptographicException>(() => PackagePasswordCipher.Decrypt(cipher, Secret));
    }

    [Fact]
    public void Decrypt_InvalidBase64_ThrowsFormatException()
    {
        Assert.ThrowsAny<FormatException>(() => PackagePasswordCipher.Decrypt("not-base64!!", Secret));
    }

    [Fact]
    public void CiphertextLayout_MatchesSpec()
    {
        var cipher = PackagePasswordCipher.Encrypt(Password, Secret);
        var bytes = Convert.FromBase64String(cipher);
        // 0x01 version byte ‖ 12B nonce ‖ cipher (>= 1B) ‖ 16B tag
        Assert.Equal(0x01, bytes[0]);
        Assert.Equal(1 + 12 + Encoding8(Password) + 16, bytes.Length);
    }

    /// <summary>
    /// 允许第三方（服务端）以共享规范自行构造密文：用与实现相同的布局手工加密后必须可解。
    /// 这是跨仓库兼容性的直接回归锚点（GeneralSpace 的 PackagePasswordCipher 使用同一布局）。
    /// </summary>
    [Fact]
    public void Decrypt_HandCraftedServerPayload_RoundTrip()
    {
        // Server side: key = SHA256(prefix + secret), AES-GCM, layout 0x01 ‖ nonce ‖ cipher ‖ tag.
        var key = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("GeneralUpdate.PackagePassword.v1:" + Secret));
        var plain = System.Text.Encoding.UTF8.GetBytes(Password);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipherBytes = new byte[plain.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plain, cipherBytes, tag);

        var payload = new byte[1 + 12 + cipherBytes.Length + 16];
        payload[0] = 0x01;
        Buffer.BlockCopy(nonce, 0, payload, 1, 12);
        Buffer.BlockCopy(cipherBytes, 0, payload, 13, cipherBytes.Length);
        Buffer.BlockCopy(tag, 0, payload, 13 + cipherBytes.Length, 16);

        var decrypted = PackagePasswordCipher.Decrypt(Convert.ToBase64String(payload), Secret);
        Assert.Equal(Password, decrypted);
    }

    private static int Encoding8(string value) => System.Text.Encoding.UTF8.GetByteCount(value);
}
