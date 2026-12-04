using System;
using GeneralUpdate.Extension.Common.DTOs;

namespace GeneralUpdate.Extension.Common.Models;

/// <summary>
/// Describes an available update for an installed extension, as returned by
/// <c>IExtensionHost.CheckForUpdatesAsync</c>.
/// </summary>
public class ExtensionUpdateInfo
{
    /// <summary>Extension ID.</summary>
    public string ExtensionId { get; set; } = string.Empty;

    /// <summary>Extension name.</summary>
    public string? ExtensionName { get; set; }

    /// <summary>Version currently installed locally.</summary>
    public string? InstalledVersion { get; set; }

    /// <summary>Version available on the server.</summary>
    public string? AvailableVersion { get; set; }

    /// <summary>Package size in bytes of the available version.</summary>
    public long? FileSize { get; set; }

    /// <summary>Release notes / description of the available version.</summary>
    public string? Description { get; set; }

    /// <summary>Server metadata of the available version (for direct download).</summary>
    public ExtensionDTO? Available { get; set; }

    /// <summary>
    /// Whether the available version is compatible with the host version and current platform.
    /// Incompatible updates are excluded from results by default.
    /// </summary>
    public bool IsCompatible { get; set; } = true;
}
