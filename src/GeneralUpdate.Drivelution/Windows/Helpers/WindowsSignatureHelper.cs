using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Core.Utilities;

namespace GeneralUpdate.Drivelution.Windows.Helpers;

/// <summary>
/// Windows签名验证助手
/// Windows signature validation helper
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsSignatureHelper
{
    /// <summary>
    /// 验证文件的Authenticode数字签名
    /// Validates file's Authenticode digital signature
    /// </summary>
    /// <param name="filePath">文件路径 / File path</param>
    /// <param name="trustedPublishers">信任的发布者列表 / Trusted publishers list</param>
    /// <param name="trustedThumbprints">信任的证书指纹列表（匹配任一即通过）/ Trusted certificate thumbprints (any match passes)</param>
    /// <returns>是否验证通过 / Whether validation succeeded</returns>
    public static async Task<bool> ValidateAuthenticodeSignatureAsync(
        string filePath,
        IEnumerable<string> trustedPublishers,
        IEnumerable<string>? trustedThumbprints = null)
    {
        return await Task.Run(() => ValidateAuthenticodeSignature(filePath, trustedPublishers, trustedThumbprints));
    }

    /// <summary>
    /// 验证文件的Authenticode数字签名（同步版本）
    /// Validates file's Authenticode digital signature (sync version)
    /// </summary>
    /// <param name="filePath">文件路径 / File path</param>
    /// <param name="trustedPublishers">信任的发布者列表 / Trusted publishers list</param>
    /// <param name="trustedThumbprints">信任的证书指纹列表 / Trusted certificate thumbprints</param>
    /// <returns>是否验证通过 / Whether validation succeeded</returns>
    public static bool ValidateAuthenticodeSignature(
        string filePath,
        IEnumerable<string> trustedPublishers,
        IEnumerable<string>? trustedThumbprints = null)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"File not found: {filePath}");
        }

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // Authenticode signature validation is only supported on Windows
            return false;
        }

        try
        {
            // Implement Authenticode signature validation using X509Certificate2
            // This provides a managed way to validate code signatures on Windows
            
            try
            {
                // Attempt to create X509Certificate from the file, then convert to X509Certificate2
                // This works for signed PE files (.exe, .dll, .sys, etc.)
                using var cert = X509Certificate.CreateFromSignedFile(filePath);
                
                if (cert == null)
                {
                    // No digital signature found in file
                    return false;
                }

                // Convert to X509Certificate2 for additional properties
                using var cert2 = new X509Certificate2(cert);

                // Check if certificate is currently valid
                if (DateTime.Now < cert2.NotBefore || DateTime.Now > cert2.NotAfter)
                {
                    // Certificate is not within its validity period
                    GeneralTracer.Warn(
                        $"Authenticode signature rejected for '{filePath}': the signer certificate '{cert2.Subject}' " +
                        $"is not within its validity period ({cert2.NotBefore:yyyy-MM-dd} – {cert2.NotAfter:yyyy-MM-dd}).");
                    return false;
                }

                var thumbprints = trustedThumbprints?
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim())
                    .ToList() ?? new List<string>();
                var publishers = trustedPublishers?
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(p => p.Trim())
                    .ToList() ?? new List<string>();

                if (SignerTrust.IsTrusted(cert2, publishers, thumbprints))
                {
                    // File is signed by a trusted publisher or certificate
                    var reason = thumbprints.Count == 0 && publishers.Count == 0
                        ? "no signer trust is configured, any valid signature is accepted"
                        : "matches a trusted publisher or thumbprint";
                    GeneralTracer.Info($"Authenticode signature accepted for '{filePath}': signer '{cert2.Subject}' ({reason}).");
                    return true;
                }

                // File is signed but not by a trusted publisher
                GeneralTracer.Warn(
                    $"Authenticode signature rejected for '{filePath}': signer '{cert2.Subject}' (thumbprint {cert2.Thumbprint}) " +
                    "matches none of the trusted publishers or thumbprints.");
                return false;
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // File is not signed or signature is invalid
                GeneralTracer.Warn($"Authenticode signature rejected for '{filePath}': the file is not signed or its signature is invalid.");
                return false;
            }
        }
        catch (Exception ex)
        {
            throw new DriverValidationException(
                $"Failed to validate Authenticode signature for file: {filePath}",
                "Signature",
                ex);
        }
    }

    /// <summary>
    /// 检查文件是否已签名
    /// Checks if file is signed
    /// </summary>
    /// <param name="filePath">文件路径 / File path</param>
    /// <returns>是否已签名 / Whether signed</returns>
    public static bool IsFileSigned(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        try
        {
            // Use X509Certificate.CreateFromSignedFile to check if file has a signature
            try
            {
                using var cert = X509Certificate.CreateFromSignedFile(filePath);
                bool isSigned = cert != null;
                return isSigned;
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                // File is not signed
                return false;
            }
        }
        catch (Exception ex)
        {
            // Machinery failure while probing the signature — distinct from the
            // "not signed" CryptographicException handled above. Trace it.
            GeneralTracer.Warn($"WindowsSignatureHelper.IsFileSigned: signature probe failed for '{filePath}'. {ex.Message}");
            return false;
        }
    }
}
