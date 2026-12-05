using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace DrivelutionTest.Utilities;

/// <summary>
/// The signer trust decision behind the Windows signature check: an allowlist accepts what it
/// lists, and only the absence of every allowlist accepts any valid signature.
/// </summary>
public class SignerTrustTests
{
    private static readonly string[] NoPublishers = Array.Empty<string>();
    private static readonly string[] NoThumbprints = Array.Empty<string>();

    [Fact]
    public void IsTrusted_NoTrustConfigured_AcceptsAnySigner()
    {
        Assert.True(SignerTrust.IsTrusted(Certificate("CN=Anyone"), NoPublishers, NoThumbprints));
    }

    [Fact]
    public void IsTrusted_ListedThumbprint_AcceptsTheSigner()
    {
        var certificate = Certificate("CN=Test Driver Publisher");

        // Thumbprints are compared without regard to case.
        Assert.True(SignerTrust.IsTrusted(certificate, NoPublishers, new[] { certificate.Thumbprint.ToLowerInvariant() }));
    }

    [Fact]
    public void IsTrusted_ThumbprintAllowlistOnly_RejectsAnUnlistedSigner()
    {
        // The certificate-only configuration: an unlisted certificate used to fall through to
        // the "no publishers, accept any signature" clause.
        var listed = Certificate("CN=Trusted Vendor");
        var other = Certificate("CN=Someone Else");

        Assert.False(SignerTrust.IsTrusted(other, NoPublishers, new[] { listed.Thumbprint }));
    }

    [Fact]
    public void IsTrusted_PublisherAllowlistOnly_AcceptsAMatchingSigner_AndRejectsTheOthers()
    {
        var certificate = Certificate("CN=Test Driver Publisher, O=Contoso");

        Assert.True(SignerTrust.IsTrusted(certificate, new[] { "contoso" }, NoThumbprints));
        Assert.False(SignerTrust.IsTrusted(certificate, new[] { "Fabrikam" }, NoThumbprints));
    }

    [Fact]
    public void IsTrusted_EitherAllowlistMayMatch()
    {
        var certificate = Certificate("CN=Test Driver Publisher");

        Assert.True(SignerTrust.IsTrusted(certificate, new[] { "Fabrikam" }, new[] { certificate.Thumbprint }));
        Assert.False(SignerTrust.IsTrusted(certificate, new[] { "Fabrikam" }, new[] { new string('0', 40) }));
    }

    private static X509Certificate2 Certificate(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return new X509Certificate2(created.Export(X509ContentType.Pfx));
    }
}
