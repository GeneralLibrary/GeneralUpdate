using System.Security.Cryptography.X509Certificates;

namespace GeneralUpdate.Drivelution.Core.Utilities;

/// <summary>
/// Decides whether a package's signer is trusted.
/// </summary>
internal static class SignerTrust
{
    /// <summary>
    /// 判断包的签名者是否受信任：指纹或发布者匹配即通过；只有在两个信任列表都为空时才接受任意有效签名——
    /// 配置了白名单却不匹配，不能被当作“未配置”放行。
    /// Decides whether a package's signer is trusted: a listed thumbprint or a matching publisher
    /// entry accepts it. Any valid signature is accepted only when both allowlists are empty —
    /// an allowlist that merely does not match never does.
    /// </summary>
    /// <param name="certificate">签名者证书 / The signer certificate</param>
    /// <param name="trustedPublishers">信任的发布者（主题片段或指纹）/ Trusted publishers (subject fragments or thumbprints)</param>
    /// <param name="trustedThumbprints">信任的证书指纹 / Trusted certificate thumbprints</param>
    public static bool IsTrusted(
        X509Certificate2 certificate,
        IReadOnlyCollection<string> trustedPublishers,
        IReadOnlyCollection<string> trustedThumbprints)
    {
        // Thumbprint match: an exact fingerprint match is accepted before any publisher check.
        if (trustedThumbprints.Any(t => certificate.Thumbprint.Equals(t, StringComparison.OrdinalIgnoreCase)))
        {
            // Signed by a certificate with a trusted thumbprint
            return true;
        }

        // Only accept an arbitrary signer when no trust is configured at all
        if (trustedPublishers.Count == 0 && trustedThumbprints.Count == 0)
        {
            // No trusted publishers or thumbprints specified, accepting any valid signature
            return true;
        }

        // Check if the certificate subject or thumbprint matches any trusted publisher
        return trustedPublishers.Any(publisher =>
            certificate.Subject.Contains(publisher, StringComparison.OrdinalIgnoreCase) ||
            certificate.Thumbprint.Equals(publisher, StringComparison.OrdinalIgnoreCase));
    }
}
