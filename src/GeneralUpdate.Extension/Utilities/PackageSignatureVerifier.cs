using System;
using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace GeneralUpdate.Extension.Utilities;

/// <summary>
/// Verifies RSA-SHA256 package signatures. SHA256 is computed over the package bytes and the
/// digest is verified against a base64 signature using an RSA public key.
/// Keys are configured as a standard .NET XML public key blob
/// (<c>&lt;RSAKeyValue&gt;&lt;Modulus&gt;…&lt;/Modulus&gt;&lt;Exponent&gt;AQAB&lt;/Exponent&gt;&lt;/RSAKeyValue&gt;</c>).
/// Signing convention: <c>rsa.SignHash(SHA256(packageBytes), SHA256, Pkcs1)</c>.
/// </summary>
public static class PackageSignatureVerifier
{
    /// <summary>
    /// Verifies the RSA-SHA256 signature of a file.
    /// </summary>
    /// <param name="filePath">Package file to verify.</param>
    /// <param name="signatureBase64">Base64-encoded signature over the file's SHA256 digest.</param>
    /// <param name="publicKeyXml">RSA public key in .NET XML format.</param>
    /// <param name="error">Failure reason when verification did not pass.</param>
    /// <returns>True when the signature is valid.</returns>
    public static bool Verify(string filePath, string? signatureBase64, string? publicKeyXml, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(signatureBase64))
        {
            error = "Package signature is missing.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(publicKeyXml))
        {
            error = "No signing public key configured.";
            return false;
        }

        byte[] signature;
        try
        {
            signature = Convert.FromBase64String(signatureBase64);
        }
        catch (FormatException)
        {
            error = "Package signature is not valid base64.";
            return false;
        }

        RSAParameters parameters;
        try
        {
            parameters = ParsePublicKeyXml(publicKeyXml!);
        }
        catch (Exception ex)
        {
            error = $"Signing public key could not be parsed: {ex.Message}";
            return false;
        }

        try
        {
            byte[] hash;
            using (var sha256 = SHA256.Create())
            using (var stream = File.OpenRead(filePath))
            {
                hash = sha256.ComputeHash(stream);
            }

            using var rsa = RSA.Create();
            rsa.ImportParameters(parameters);
            return rsa.VerifyHash(hash, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (Exception ex)
        {
            error = $"Signature verification failed: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Convenience helper for signing in tests/tools: signs a file's SHA256 digest with an RSA private key.
    /// </summary>
    public static string Sign(string filePath, RSA privateKey)
    {
        byte[] hash;
        using (var sha256 = SHA256.Create())
        using (var stream = File.OpenRead(filePath))
        {
            hash = sha256.ComputeHash(stream);
        }

        var signature = privateKey.SignHash(hash, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return Convert.ToBase64String(signature);
    }

    /// <summary>
    /// Parses a .NET XML public key (<c>RSAKeyValue</c>) into <see cref="RSAParameters"/>.
    /// Only public key elements (Modulus/Exponent) are accepted.
    /// </summary>
    public static RSAParameters ParsePublicKeyXml(string publicKeyXml)
    {
        var doc = XDocument.Parse(publicKeyXml);
        var root = doc.Root ?? throw new FormatException("Missing RSAKeyValue root element.");

        var modulusEl = root.Element("Modulus");
        var exponentEl = root.Element("Exponent");
        if (modulusEl == null || exponentEl == null)
            throw new FormatException("RSAKeyValue must contain Modulus and Exponent elements.");

        return new RSAParameters
        {
            Modulus = Convert.FromBase64String(modulusEl.Value),
            Exponent = Convert.FromBase64String(exponentEl.Value)
        };
    }
}
