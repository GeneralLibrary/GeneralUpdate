using System;
using System.Collections.Generic;

namespace GeneralUpdate.Extension.Common.Models;

/// <summary>
/// Classification of an integrity/consistency issue found by <c>IExtensionHost.ScanAsync</c>.
/// </summary>
public enum ExtensionHealthIssueType
{
    /// <summary>Extension is registered in the catalog but its install directory is missing.</summary>
    DirectoryMissing = 0,

    /// <summary>A directory exists on disk without a catalog entry and without a valid manifest (orphan).</summary>
    OrphanDirectory = 1,

    /// <summary>Orphaned leftover directory under the backup folder.</summary>
    OrphanBackup = 2,

    /// <summary>Leftover downloaded package (.zip) in the extensions root.</summary>
    LeftoverPackage = 3,

    /// <summary>manifest.json exists but could not be parsed (reported only; loading already skips it).</summary>
    CorruptManifest = 4,

    /// <summary>An orphan directory carried a valid manifest and was adopted into the catalog.</summary>
    AdoptedOrphan = 5
}

/// <summary>
/// A single health issue found during a catalog scan.
/// </summary>
public class ExtensionHealthIssue
{
    /// <summary>Extension ID this issue relates to (may be empty for orphans).</summary>
    public string? ExtensionId { get; set; }

    /// <summary>Filesystem path the issue was found at.</summary>
    public string? Path { get; set; }

    /// <summary>Issue classification.</summary>
    public ExtensionHealthIssueType IssueType { get; set; }

    /// <summary>Human-readable details.</summary>
    public string? Details { get; set; }

    /// <summary>Whether the issue was repaired (only possible when <c>repair: true</c>).</summary>
    public bool Repaired { get; set; }
}

/// <summary>
/// Result of a catalog health scan performed by <c>IExtensionHost.ScanAsync</c>.
/// </summary>
public class ExtensionScanReport
{
    /// <summary>All issues found, including ones already repaired when repair was enabled.</summary>
    public List<ExtensionHealthIssue> Issues { get; set; } = new();

    /// <summary>Number of extensions currently registered in the catalog.</summary>
    public int InstalledCount { get; set; }

    /// <summary>True when no issues were found.</summary>
    public bool IsHealthy => Issues.Count == 0;
}
