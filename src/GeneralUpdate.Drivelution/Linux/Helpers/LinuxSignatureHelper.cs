using System.Runtime.Versioning;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution.Core.Execution;

namespace GeneralUpdate.Drivelution.Linux.Helpers;

/// <summary>
/// Linux签名验证助手：基于 gpg 的签名验证。
/// 支持两类信任项：公钥文件路径（自动 --import）与密钥指纹（40/16 位十六进制，做强校验——
/// 签名密钥指纹必须与之一致，避免“信任链上任意密钥都放行”的问题）。不再自动从 keyserver 拉取密钥。
/// Linux signature validation helper based on gpg. Trusted entries are either key file paths
/// (imported automatically) or key fingerprints (40/16-char hex, strictly enforced: the signing
/// key's fingerprint must match). Keys are never fetched from a keyserver automatically.
/// </summary>
[SupportedOSPlatform("linux")]
public static class LinuxSignatureHelper
{
    /// <summary>
    /// 验证 GPG 签名
    /// Validates a GPG signature
    /// </summary>
    /// <param name="commandRunner">命令执行器 / Command runner</param>
    /// <param name="filePath">文件路径 / File path</param>
    /// <param name="signaturePath">签名文件路径 / Signature file path</param>
    /// <param name="trustedKeys">信任项（指纹或公钥文件路径）/ Trusted entries (fingerprints or key file paths)</param>
    /// <param name="cancellationToken">取消令牌 / Cancellation token</param>
    /// <returns>是否验证通过 / Whether validation succeeded</returns>
    public static async Task<bool> ValidateGpgSignatureAsync(
        ICommandRunner commandRunner,
        string filePath,
        string signaturePath,
        IEnumerable<string> trustedKeys,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"File not found: {filePath}");
        }

        if (!File.Exists(signaturePath))
        {
            // Signature file not found
            return false;
        }

        try
        {
            var keys = trustedKeys?
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct()
                .ToList() ?? new List<string>();

            // Import key files; fingerprints/identifiers must already exist in the keyring.
            foreach (var key in keys.Where(File.Exists))
            {
                if (!await ImportGpgKeyAsync(commandRunner, key, cancellationToken))
                {
                    GeneralTracer.Warn($"LinuxSignatureHelper: failed to import key file '{key}'.");
                }
            }

            foreach (var key in keys.Where(k => !File.Exists(k)))
            {
                if (!await KeyExistsInKeyringAsync(commandRunner, key, cancellationToken))
                {
                    GeneralTracer.Warn(
                        $"LinuxSignatureHelper: trusted key '{key}' is not in the keyring. " +
                        "Import it manually (gpg --import) or provide a key file path.");
                }
            }

            // Cryptographic verification (gpg writes its human output to stderr).
            // --trust-model always: the Web-of-Trust check is not meaningful in minimal
            // environments and would fail signatures from imported vendor keys; the actual
            // trust decision is the explicit fingerprint match below.
            var verify = await commandRunner.RunAsync(
                "gpg",
                new[] { "--verify", "--trust-model", "always", "--with-colons", "--with-fingerprint", signaturePath, filePath },
                cancellationToken);

            if (!verify.Success)
            {
                GeneralTracer.Warn($"LinuxSignatureHelper: signature verification failed. {verify.StandardError.Trim()}");
                return false;
            }

            // Fingerprint enforcement: when any fingerprint-form trusted entry is present,
            // the signing key fingerprint must match one of them.
            var fingerprints = keys.Where(IsFingerprint).ToList();
            if (fingerprints.Count > 0)
            {
                var signingFingerprints = ExtractFingerprints(verify.StandardOutput + verify.StandardError);
                var matched = fingerprints.Any(f => signingFingerprints.Any(s =>
                    s.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                    (f.Length == 16 && s.EndsWith(f, StringComparison.OrdinalIgnoreCase))));

                if (!matched)
                {
                    GeneralTracer.Warn(
                        "LinuxSignatureHelper: signature is valid but the signing key fingerprint " +
                        "does not match any trusted fingerprint.");
                    return false;
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            // Failed to validate GPG signature
            throw new DriverValidationException(
                $"Failed to validate GPG signature: {ex.Message}",
                "Signature",
                ex);
        }
    }

    /// <summary>
    /// 检查文件是否有GPG签名
    /// Checks if file has GPG signature
    /// </summary>
    /// <param name="filePath">文件路径 / File path</param>
    /// <returns>是否有签名 / Whether has signature</returns>
    public static bool HasGpgSignature(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return false;
        }

        // Check for common signature file extensions
        var signatureExtensions = new[] { ".sig", ".asc", ".sign" };
        return signatureExtensions.Any(ext => File.Exists(filePath + ext));
    }

    /// <summary>
    /// 判断信任项是否为密钥指纹（40 位完整指纹或 16 位短指纹，纯十六进制）
    /// Checks whether a trusted entry looks like a key fingerprint (40 or 16 hex chars)
    /// </summary>
    public static bool IsFingerprint(string value) =>
        (value.Length == 40 || value.Length == 16) &&
        value.All(char.IsAsciiHexDigit);

    /// <summary>
    /// 从 gpg --with-colons --with-fingerprint 输出中提取 fpr 行的指纹
    /// Extracts fingerprints from fpr: lines of colon-listing gpg output
    /// </summary>
    public static List<string> ExtractFingerprints(string gpgOutput)
    {
        var result = new List<string>();
        foreach (var line in gpgOutput.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("fpr:", StringComparison.Ordinal))
                continue;

            var parts = trimmed.Split(':');
            if (parts.Length > 9 && !string.IsNullOrEmpty(parts[9]))
                result.Add(parts[9]);
        }

        return result;
    }

    private static async Task<bool> ImportGpgKeyAsync(
        ICommandRunner commandRunner,
        string keyFilePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await commandRunner.RunAsync(
                "gpg", new[] { "--import", keyFilePath }, cancellationToken);
            return result.Success;
        }
        catch (Exception ex)
        {
            // Trace the failure: downstream validation would otherwise misreport a
            // missing key as an "invalid signature".
            GeneralTracer.Warn($"LinuxSignatureHelper.ImportGpgKeyAsync: GPG key import failed. {ex.Message}");
            return false;
        }
    }

    private static async Task<bool> KeyExistsInKeyringAsync(
        ICommandRunner commandRunner,
        string keyIdentifier,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await commandRunner.RunAsync(
                "gpg", new[] { "--list-keys", keyIdentifier }, cancellationToken);
            return result.Success;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"LinuxSignatureHelper.KeyExistsInKeyringAsync: check failed. {ex.Message}");
            return false;
        }
    }
}
