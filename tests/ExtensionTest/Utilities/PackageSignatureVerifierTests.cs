using System.Security.Cryptography;
using GeneralUpdate.Extension.Utilities;

namespace ExtensionTest;

public class PackageSignatureVerifierTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _packagePath;

    public PackageSignatureVerifierTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ExtSigTest_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _packagePath = Path.Combine(_tempDir, "package.zip");
        File.WriteAllBytes(_packagePath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private static (string publicKeyXml, RSA privateKey) CreateKeyPair()
    {
        var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(false);
        var xml = "<RSAKeyValue>" +
                  $"<Modulus>{Convert.ToBase64String(parameters.Modulus!)}</Modulus>" +
                  $"<Exponent>{Convert.ToBase64String(parameters.Exponent!)}</Exponent>" +
                  "</RSAKeyValue>";
        return (xml, rsa);
    }

    [Fact]
    public void Verify_正确签名_通过()
    {
        var (publicKeyXml, privateKey) = CreateKeyPair();
        using (privateKey)
        {
            var signature = PackageSignatureVerifier.Sign(_packagePath, privateKey);
            var ok = PackageSignatureVerifier.Verify(_packagePath, signature, publicKeyXml, out var error);

            Assert.True(ok, error);
            Assert.Null(error);
        }
    }

    [Fact]
    public void Verify_文件被篡改_拒绝()
    {
        var (publicKeyXml, privateKey) = CreateKeyPair();
        using (privateKey)
        {
            var signature = PackageSignatureVerifier.Sign(_packagePath, privateKey);
            File.WriteAllBytes(_packagePath, new byte[] { 1, 2, 3, 4, 5, 6, 7, 9 }); // 1 byte flipped

            var ok = PackageSignatureVerifier.Verify(_packagePath, signature, publicKeyXml, out _);

            Assert.False(ok);
        }
    }

    [Fact]
    public void Verify_错误公钥_拒绝()
    {
        var (publicKeyXml, privateKey) = CreateKeyPair();
        using (privateKey)
        using (var otherKey = RSA.Create(2048))
        {
            var signature = PackageSignatureVerifier.Sign(_packagePath, privateKey);
            var otherParameters = otherKey.ExportParameters(false);
            var otherXml = "<RSAKeyValue>" +
                           $"<Modulus>{Convert.ToBase64String(otherParameters.Modulus!)}</Modulus>" +
                           $"<Exponent>{Convert.ToBase64String(otherParameters.Exponent!)}</Exponent>" +
                           "</RSAKeyValue>";

            var ok = PackageSignatureVerifier.Verify(_packagePath, signature, otherXml, out _);

            Assert.False(ok);
        }
    }

    [Fact]
    public void Verify_缺失签名_返回False并给出原因()
    {
        var (publicKeyXml, _) = CreateKeyPair();

        var ok = PackageSignatureVerifier.Verify(_packagePath, null, publicKeyXml, out var error);

        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public void Verify_非法公钥XML_返回False并给出原因()
    {
        var ok = PackageSignatureVerifier.Verify(_packagePath, "c2ln", "<not-rsa/>", out var error);

        Assert.False(ok);
        Assert.NotNull(error);
    }

    [Fact]
    public void Verify_非法Base64签名_返回False()
    {
        var (publicKeyXml, _) = CreateKeyPair();

        var ok = PackageSignatureVerifier.Verify(_packagePath, "!!!not-base64!!!", publicKeyXml, out var error);

        Assert.False(ok);
        Assert.Contains("base64", error, StringComparison.OrdinalIgnoreCase);
    }
}
