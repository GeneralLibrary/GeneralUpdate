using System;
using System.IO;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace GeneralUpdate.Core.Security;

/// <summary>
/// Verifies RSA-SHA256 package signatures. SHA-256 is computed over the package bytes and
/// the digest is verified against a Base64 signature using an RSA public key in .NET XML
/// format (<c>&lt;RSAKeyValue&gt;&lt;Modulus&gt;…&lt;/Modulus&gt;&lt;Exponent&gt;AQAB&lt;/Exponent&gt;&lt;/RSAKeyValue&gt;</c>).
/// Signing convention: <c>rsa.SignHash(SHA256(packageBytes), SHA256, Pkcs1)</c>.
/// </summary>
/// <remarks>
/// This is the same convention GeneralUpdate.Extension uses for extension package signatures,
/// so one signing key serves both flows. The implementations are deliberately kept in sync
/// per package; keep the two files byte-compatible when changing either.
/// </remarks>
public static class PackageSignatureVerifier
{
    /// <summary>
    /// Verifies the RSA-SHA256 signature of a file.
    /// </summary>
    /// <param name="filePath">Package file to verify.</param>
    /// <param name="signatureBase64">Base64-encoded signature over the file's SHA-256 digest.</param>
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
    /// Convenience helper for signing in tests/tools: signs a file's SHA-256 digest with an
    /// RSA private key. Internal on purpose — a client library must not carry private-key
    /// signing in its public surface (GeneralUpdate.Extension ships its own public copy).
    /// </summary>
    internal static string Sign(string filePath, RSA privateKey)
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

    private static RSAParameters ParsePublicKeyXml(string publicKeyXml)
    {
        var root = XElement.Parse(publicKeyXml);
        if (root.Name.LocalName != "RSAKeyValue")
            throw new ArgumentException("The signing public key must be an RSAKeyValue XML blob.");

        byte[] Modulus() => Convert.FromBase64String(GetElementText(root, "Modulus"));
        byte[] Exponent() => Convert.FromBase64String(GetElementText(root, "Exponent"));

        return new RSAParameters
        {
            Modulus = Modulus(),
            Exponent = Exponent()
        };
    }

    private static string GetElementText(XElement root, string name)
    {
        var element = root.Element(XName.Get(name, root.Name.NamespaceName));
        if (element == null || string.IsNullOrWhiteSpace(element.Value))
            throw new ArgumentException($"The signing public key XML is missing the '{name}' element.");
        return element.Value.Trim();
    }
}
