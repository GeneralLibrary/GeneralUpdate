using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace GeneralUpdate.Core.Configuration;

/// <summary>
///     Represents a version information object returned by the update server.
///     Corresponds to the data structure of the server-side JSON response, containing all metadata related to
///     a single version, including version identifier, download URL, update log, and upgrade mode.
/// </summary>
/// <remarks>
///     <para>
///         <c>VersionEntry</c> is the data contract between the client and the update server, deserialized from
///         the JSON response of the version check API. Each <c>VersionEntry</c> instance represents an available
///         update version.
///     </para>
///     <para>
///         This object is used throughout the update workflow:
///         <list type="number">
///             <item>
///                 <description>
///                     Version check phase: Retrieves the version list from the server to determine whether a
///                     new version exists.
///                 </description>
///             </item>
///             <item>
///                 <description>
///                     Update download phase: Downloads the update package via the <see cref="Url" /> property.
///                 </description>
///             </item>
///             <item>
///                 <description>
///                     Differential update phase: Uses <see cref="Hash" /> for file verification, and
///                     <see cref="FromVersion" /> to determine the scope of the
///                     differential patch.
///                 </description>
///             </item>
///             <item>
///                 <description>
///                     IPC transmission phase: Passed to the upgrade process as list elements in
///                     <see cref="ProcessContract.UpdateVersions" />.
///                 </description>
///             </item>
///         </list>
///     </para>
///     <para>
///         All properties are annotated with <see cref="JsonPropertyNameAttribute" /> to map server-side JSON
///         response field names. Most properties are nullable to tolerate potentially missing fields from the server.
///     </para>
/// </remarks>
/// <seealso cref="ProcessContract" />
/// <seealso cref="ConfigurationMapper" />
public class VersionEntry : VersionIdentity
{
    /// <summary>
    ///     The unique identifier (primary key ID) of the version record.
    /// </summary>
    [JsonPropertyName("recordId")]
    public int RecordId { get; set; }

    /// <summary>
    ///     The version name or label (e.g., "v1.0.1", "Release Candidate 2").
    /// </summary>
    [JsonPropertyName("name")]
    public override string? Name { get; set; }

    /// <summary>
    ///     The hash value of the update package file (typically SHA256), used for integrity verification after download.
    /// </summary>
    [JsonPropertyName("hash")]
    public override string? Hash { get; set; }

    /// <summary>
    ///     The release date of the version.
    /// </summary>
    [JsonPropertyName("releaseDate")]
    public override DateTime? ReleaseDate { get; set; }

    /// <summary>
    ///     The download URL of the update package.
    ///     The client downloads the update package file from this address.
    /// </summary>
    [JsonPropertyName("url")]
    public override string? Url { get; set; }

    /// <summary>
    ///     The version number string of this version information (e.g., "1.0.0").
    /// </summary>
    [JsonPropertyName("version")]
    public override string? Version { get; set; }

    /// <summary>
    ///     The application type identifier, used to distinguish between main application updates and updater updates.
    /// </summary>
    /// <remarks>
    ///     Takes an integer enum value: typically 0 for the main application (Client) and 1 for the updater (Upgrade).
    ///     Works with <see cref="UpdateConfiguration.AppType" /> to determine whether this version is used for
    ///     <see cref="UpdateContext.IsMainUpdate" /> or <see cref="UpdateContext.IsUpgradeUpdate" />.
    /// </remarks>
    [JsonPropertyName("appType")]
    public override int? AppType { get; set; }

    /// <summary>
    ///     The target platform identifier, used to distinguish update packages for different operating systems or architectures.
    /// </summary>
    [JsonPropertyName("platform")]
    public override int? Platform { get; set; }

    /// <summary>
    ///     The product identifier associated with this version, used for version filtering in multi-product environments.
    /// </summary>
    [JsonPropertyName("productId")]
    public override string? ProductId { get; set; }

    /// <summary>
    ///     Whether the update is forced.
    ///     If <c>true</c>, the client must apply this update to continue using the application.
    /// </summary>
    [JsonPropertyName("isForcibly")]
    public bool? IsForcibly { get; set; }

    /// <summary>
    ///     The compression format name of the update package (e.g., "zip", "7z", "tar.gz").
    /// </summary>
    [JsonPropertyName("format")]
    public string? Format { get; set; }

    /// <summary>
    ///     The archive password issued by the server, encrypted (AES-256-GCM) under this
    ///     client's AppKey-derived key. Decrypt with
    ///     <see cref="Security.PackagePasswordCipher.Decrypt"/> using the AppSecretKey before
    ///     passing it to the decompression pipeline. Null for unencrypted packages and for
    ///     formats without encryption support (the pipeline skips it for those).
    /// </summary>
    [JsonPropertyName("password")]
    public string? Password { get; set; }

    /// <summary>
    ///     <c>true</c> when <see cref="Password"/> is the archive password as-is instead of the
    ///     server-issued ciphertext, and must be used without decryption. Set for OSS version
    ///     files, whose <c>Password</c> field is plaintext because the developer packages those
    ///     archives. <c>false</c> (the default) keeps the encrypted contract of the version API.
    /// </summary>
    [JsonPropertyName("passwordIsPlaintext")]
    public bool IsPasswordPlaintext { get; set; }

    /// <summary>
    ///     The Base64-encoded RSA-SHA256 signature over the package's SHA-256 digest.
    ///     Optional: verified by the client when a signing public key is configured
    ///     (<c>UpdateRequest.PackageSignaturePublicKey</c>); ignored otherwise.
    /// </summary>
    [JsonPropertyName("signature")]
    public string? Signature { get; set; }

    /// <summary>
    ///     The size of the update package file in bytes.
    /// </summary>
    [JsonPropertyName("size")]
    public long? Size { get; set; }

    /// <summary>
    ///     The HTTP authentication scheme for download requests (e.g., "Bearer", "Basic").
    /// </summary>
    /// <remarks>
    ///     Used when additional authentication is required for downloading the update package, corresponding to the
    ///     authentication method configured on the server side.
    /// </remarks>
    [JsonPropertyName("authScheme")]
    public string? AuthScheme { get; set; }

    /// <summary>
    ///     The HTTP authentication token for download requests.
    /// </summary>
    /// <remarks>
    ///     Used in conjunction with <see cref="AuthScheme" />, appended to HTTP request headers during update
    ///     package download for authentication.
    /// </remarks>
    [JsonPropertyName("authToken")]
    public string? AuthToken { get; set; }

    /// <summary>
    ///     The update log or release notes text for this version.
    /// </summary>
    [JsonPropertyName("updateLog")]
    public string? UpdateLog { get; set; }

    /// <summary>
    ///     The expiration time (UTC) of the signed download URL.
    ///     After expiration, the URL becomes invalid and must be re-acquired.
    /// </summary>
    [JsonPropertyName("urlExpireTimeUtc")]
    public DateTime? UrlExpireTimeUtc { get; set; }

    /// <summary>
    ///     Whether this version package is frozen (archived and not used for active updates).
    ///     Frozen version packages will not be used for update detection or download.
    /// </summary>
    [JsonPropertyName("isFreeze")]
    public bool? IsFreeze { get; set; }

    /// <summary>
    ///     Package type: 0=Unspecified, 1=Chain (differential patch), 2=Full (self-contained replacement).
    ///     The client pipeline uses this value to decide how to apply the package.
    /// </summary>
    [JsonPropertyName("packageType")]
    public int PackageType { get; set; }

    /// <summary>
    ///     The minimum client version required for this package.
    ///     If the current client version is below this, the package is not applicable.
    /// </summary>
    [JsonPropertyName("minClientVersion")]
    public string? MinClientVersion { get; set; }

    /// <summary>
    ///     The filename of the fallback full replacement package (without extension).
    ///     Populated by <see cref="Download.DownloadPlanBuilder"/> when a full package
    ///     is available as fallback for this chain package.
    ///     Only valid when <see cref="PackageType"/> is <c>Chain</c>.
    /// </summary>
    [JsonPropertyName("fallbackFullName")]
    public string? FallbackFullName { get; set; }

    /// <summary>
    ///     The download URL of the fallback full replacement package.
    /// </summary>
    [JsonPropertyName("fallbackFullUrl")]
    public string? FallbackFullUrl { get; set; }

    /// <summary>
    ///     The SHA256 hash of the fallback full replacement package.
    /// </summary>
    [JsonPropertyName("fallbackFullHash")]
    public string? FallbackFullHash { get; set; }

    /// <summary>
    ///     The version string of the fallback full replacement package.
    ///     Used by <see cref="Strategy.AbstractStrategy"/> to skip chain packages
    ///     already covered by a previous fallback.
    /// </summary>
    [JsonPropertyName("fallbackFullVersion")]
    public string? FallbackFullVersion { get; set; }

    /// <summary>
    ///     The encrypted archive password of the fallback full replacement package
    ///     (same format as <see cref="Password"/>). Required when the fallback full
    ///     package is encrypted while the chain package is not.
    /// </summary>
    [JsonPropertyName("fallbackFullPassword")]
    public string? FallbackFullPassword { get; set; }

    /// <summary>
    ///     The archive format extension of the fallback full replacement package
    ///     (e.g. ".zip", ".7z"). The downloaded fallback file is named with this
    ///     extension, so the fallback pipeline context must resolve it the same way.
    ///     Null falls back to the globally configured format.
    /// </summary>
    [JsonPropertyName("fallbackFullFormat")]
    public string? FallbackFullFormat { get; set; }

    /// <summary>
    ///     Diagnostic upload endpoint issued by the server for anonymous artifact upload
    ///     (e.g. <c>http://host/Fault/UploadArtifact</c>). Null when the server does not
    ///     issue the diagnostic contract. The host-side
    ///     <see cref="UpdateConfiguration.DiagnosticUploadEnabled" /> switch remains the
    ///     opt-in gate — the server only supplies the endpoint, which is mirrored to the
    ///     upgrade process via the IPC contract.
    /// </summary>
    [JsonPropertyName("diagnosticUploadUrl")]
    public string? DiagnosticUploadUrl { get; set; }

    /// <summary>
    ///     Identity headers the client must attach to diagnostic uploads (e.g.
    ///     <c>X-Tenant-Id</c> for anonymous multi-tenant servers). Null when not issued.
    /// </summary>
    [JsonPropertyName("diagnosticUploadHeaders")]
    public Dictionary<string, string>? DiagnosticUploadHeaders { get; set; }
}
