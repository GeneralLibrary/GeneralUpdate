using System.Runtime.Versioning;
using GeneralUpdate.Drivelution;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Configuration;
using GeneralUpdate.Drivelution.Abstractions.Models;
using GeneralUpdate.Drivelution.Core.Execution;
using GeneralUpdate.Drivelution.Core.Utilities;
using GeneralUpdate.Drivelution.Linux.Helpers;

namespace GeneralUpdate.Drivelution.Linux.Implementation;

/// <summary>
/// Linux驱动验证器实现
/// Linux driver validator implementation
/// </summary>
[SupportedOSPlatform("linux")]
public class LinuxDriverValidator : IDriverValidator
{
    private readonly ICommandRunner _commandRunner;
    private readonly DrivelutionOptions? _options;

    public LinuxDriverValidator()
        : this(new CommandRunner())
    {
    }

    /// <summary>
    /// Initializes a new validator with a command runner and optional options.
    /// Options' <see cref="DrivelutionOptions.TrustedGpgKeys"/> are merged with per-driver
    /// trusted publishers during signature validation.
    /// </summary>
    public LinuxDriverValidator(ICommandRunner commandRunner, DrivelutionOptions? options = null)
    {
        _commandRunner = commandRunner ?? throw new ArgumentNullException(nameof(commandRunner));
        _options = options;
    }

    /// <inheritdoc/>
    public async Task<bool> ValidateIntegrityAsync(
        string filePath,
        string expectedHash,
        string hashAlgorithm = "SHA256",
        CancellationToken cancellationToken = default)
    {
        return await HashValidator.ValidateHashAsync(filePath, expectedHash, hashAlgorithm, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> ValidateSignatureAsync(
        string filePath,
        IEnumerable<string> trustedPublishers,
        IEnumerable<string>? trustedThumbprints = null,
        CancellationToken cancellationToken = default)
    {
        // The certificate-thumbprint concept is Windows-only; on Linux the trusted GPG entries
        // from options are merged with the per-driver publishers.
        var trustedKeys = trustedPublishers
            .Concat(_options?.TrustedGpgKeys ?? Enumerable.Empty<string>())
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct()
            .ToList();

        // Check for GPG signature file
        var signaturePath = filePath + ".sig";
        if (!File.Exists(signaturePath))
        {
            signaturePath = filePath + ".asc";
        }

        if (File.Exists(signaturePath))
        {
            return await LinuxSignatureHelper.ValidateGpgSignatureAsync(
                _commandRunner, filePath, signaturePath, trustedKeys, cancellationToken);
        }

        GeneralTracer.Warn($"No signature file found for: {filePath}");
        return trustedKeys.Count == 0; // If no trusted publishers specified, accept unsigned
    }

    /// <inheritdoc/>
    public async Task<bool> ValidateCompatibilityAsync(
        DriverInfo driverInfo,
        CancellationToken cancellationToken = default)
    {
        return await CompatibilityChecker.CheckCompatibilityAsync(driverInfo, cancellationToken);
    }
}
