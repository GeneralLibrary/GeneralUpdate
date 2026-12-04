using System;

namespace GeneralUpdate.Extension.Common.Enums;

/// <summary>
/// Identifies which phase of the extension lifecycle an <see cref="ExtensionUpdateStatus"/>
/// event belongs to. Distinguishes "download progress" from "install progress" —
/// both previously shared the same status values, making subscriber-side interpretation ambiguous.
/// </summary>
public enum ExtensionUpdatePhase
{
    /// <summary>Phase not applicable (e.g. informational events).</summary>
    None = 0,

    /// <summary>Package is being downloaded.</summary>
    Download = 1,

    /// <summary>Package is being installed/extracted.</summary>
    Install = 2,

    /// <summary>Extension is being uninstalled.</summary>
    Uninstall = 3,

    /// <summary>Extension is being loaded/unloaded (activation).</summary>
    Activation = 4,

    /// <summary>Update availability check.</summary>
    Check = 5,

    /// <summary>Rollback to a previous version.</summary>
    Rollback = 6
}
