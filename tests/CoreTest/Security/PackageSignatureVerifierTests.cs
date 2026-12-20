using System.Security.Cryptography;
using GeneralUpdate.Core.Security;

namespace CoreTest.Security;

public class PackageSignatureVerifierTests
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sig-verifier-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Sign_and_Verify_round_trip()
    {
        Directory.CreateDirectory(_root);
        var package = Path.Combine(_root, "pkg.zip");
        File.WriteAllText(package, "package bytes");
        using var rsa = RSA.Create(2048);
        var signature = PackageSignatureVerifier.Sign(package, rsa);
        var publicKeyXml = rsa.ToXmlString(includePrivateParameters: false);

        Assert.True(PackageSignatureVerifier.Verify(package, signature, publicKeyXml, out var error), error);
        Assert.Null(error);
    }

    [Fact]
    public void Verify_rejects_a_tampered_package()
    {
        Directory.CreateDirectory(_root);
        var package = Path.Combine(_root, "pkg.zip");
        File.WriteAllText(package, "original bytes");
        using var rsa = RSA.Create(2048);
        var signature = PackageSignatureVerifier.Sign(package, rsa);
        var publicKeyXml = rsa.ToXmlString(includePrivateParameters: false);
        File.WriteAllText(package, "tampered bytes");

        Assert.False(PackageSignatureVerifier.Verify(package, signature, publicKeyXml, out _));
    }

    [Fact]
    public void Verify_reports_a_missing_signature()
    {
        Directory.CreateDirectory(_root);
        var package = Path.Combine(_root, "pkg.zip");
        File.WriteAllText(package, "bytes");
        using var rsa = RSA.Create(2048);
        var publicKeyXml = rsa.ToXmlString(includePrivateParameters: false);

        Assert.False(PackageSignatureVerifier.Verify(package, null, publicKeyXml, out var error));
        Assert.Contains("missing", error);
    }

    [Fact]
    public void Verify_reports_a_malformed_public_key()
    {
        Directory.CreateDirectory(_root);
        var package = Path.Combine(_root, "pkg.zip");
        File.WriteAllText(package, "bytes");

        Assert.False(PackageSignatureVerifier.Verify(package, "AAAA", "<not-rsa/>", out var error));
        Assert.Contains("could not be parsed", error);
    }
}
