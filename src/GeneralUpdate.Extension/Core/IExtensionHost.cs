using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Common.Models;

namespace GeneralUpdate.Extension.Core;

/// <summary>
/// Main interface for extension host
/// </summary>
public interface IExtensionHost
{
    /// <summary>
    /// Get the extension catalog
    /// </summary>
    IExtensionCatalog ExtensionCatalog { get; }

    /// <summary>
    /// Query extensions from server
    /// </summary>
    /// <param name="query">Query parameters</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Paged result of extensions</returns>
    Task<HttpResponseDTO<PagedResultDTO<ExtensionDTO>>> QueryExtensionsAsync(ExtensionQueryDTO query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Iterate all extensions on the server, transparently following pagination.
    /// </summary>
    /// <param name="query">Base query parameters (PageNumber/PageSize on this object are used as the starting page and page size).</param>
    /// <param name="cancellationToken">Cancellation token</param>
    IAsyncEnumerable<ExtensionDTO> QueryAllExtensionsAsync(ExtensionQueryDTO? query = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Download an extension by ID. Downloads are processed through the shared download queue
    /// (bounded concurrency, duplicate suppression, cancellation support).
    /// </summary>
    /// <param name="extensionId">Extension ID to download</param>
    /// <param name="savePath">Path to save the extension</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if download succeeded</returns>
    /// <exception cref="InvalidOperationException">A download for this extension is already in progress.</exception>
    Task<bool> DownloadExtensionAsync(string extensionId, string savePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancel an in-progress download queued by <see cref="DownloadExtensionAsync"/>.
    /// </summary>
    void CancelDownload(string extensionId);

    /// <summary>
    /// Update an extension. Queries the server for the latest version, verifies compatibility,
    /// platform support and dependency constraints, downloads, verifies integrity (hash and,
    /// when configured, package signature), installs and rolls back on failure.
    /// </summary>
    /// <param name="extensionId">Extension ID to update</param>
    /// <param name="allowDowngrade">Allow installing a version older than the installed one. Overrides <see cref="ExtensionHostOptions.AllowDowngrade"/>.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if update succeeded (or was unnecessary); false when it failed or was blocked.</returns>
    Task<bool> UpdateExtensionAsync(string extensionId, bool allowDowngrade = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Install an extension from a local .zip package. Registers the installed extension in
    /// the catalog (writes manifest.json) so it survives restarts.
    /// </summary>
    /// <param name="extensionPath">Path to extension file</param>
    /// <param name="rollbackOnFailure">Whether to rollback on failure</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if installation succeeded</returns>
    Task<bool> InstallExtensionAsync(string extensionPath, bool rollbackOnFailure = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Install a local package with explicit integrity verification: the package's SHA256 is
    /// checked against <paramref name="expectedSha256"/> before extraction. This is the
    /// first-class offline installation path.
    /// </summary>
    /// <param name="extensionPath">Path to the extension .zip package.</param>
    /// <param name="expectedSha256">Expected lowercase hex SHA256 of the package; null skips verification.</param>
    /// <param name="rollbackOnFailure">Whether to rollback on failure.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<bool> InstallFromLocalAsync(string extensionPath, string? expectedSha256 = null, bool rollbackOnFailure = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Update multiple extensions in bulk. Returns a dictionary of extensionId → success.
    /// </summary>
    /// <param name="extensionIds">IDs of extensions to update</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Dictionary of results per extension</returns>
    Task<Dictionary<string, bool>> UpdateExtensionsAsync(IEnumerable<string> extensionIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Compare installed extensions against the server and return the extensions that have a
    /// newer compatible version available. Incompatible updates are excluded.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<List<ExtensionUpdateInfo>> CheckForUpdatesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Check for updates and immediately apply them. This is the same pipeline the built-in
    /// auto-update scheduler runs; call it manually to trigger an "update now" pass.
    /// </summary>
    /// <param name="respectAutoUpdateFlags">
    /// When true (default), only extensions whose auto-update flag is enabled are updated.
    /// When false, all available updates are applied regardless of flags.
    /// </param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Per-extension update results; extensions skipped by auto-update flags are omitted.</returns>
    Task<Dictionary<string, bool>> CheckAndApplyUpdatesAsync(bool respectAutoUpdateFlags = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Roll an extension back to a previously installed version.
    /// Uses the retained previous-version backups (see <see cref="ExtensionHostOptions.PreviousVersionBackupsToKeep"/>),
    /// or — when <see cref="ExtensionHostOptions.SideBySideVersions"/> is enabled — re-activates
    /// the requested version directory.
    /// </summary>
    /// <param name="extensionId">Extension ID.</param>
    /// <param name="version">Target version; null rolls back to the most recent retained previous version.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<bool> RollbackToAsync(string extensionId, string? version = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Scan the extensions directory for consistency problems (missing directories, orphan
    /// folders, leftover packages and backups, corrupt manifests) and optionally repair them.
    /// </summary>
    /// <param name="repair">Attempt to repair found issues.</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task<ExtensionScanReport> ScanAsync(bool repair = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Check if an extension is compatible with the host version
    /// </summary>
    /// <param name="extension">Extension to check</param>
    /// <returns>True if compatible</returns>
    bool IsExtensionCompatible(ExtensionMetadata extension);

    /// <summary>
    /// Set auto-update for an extension. When settings persistence is enabled the value is
    /// written to the extension manifest and survives restarts.
    /// </summary>
    /// <param name="extensionId">Extension ID</param>
    /// <param name="autoUpdate">Enable/disable auto-update</param>
    void SetAutoUpdate(string extensionId, bool autoUpdate);

    /// <summary>
    /// Set global auto-update setting. When settings persistence is enabled the value is
    /// written to the host settings file and survives restarts.
    /// </summary>
    /// <param name="enabled">Enable/disable global auto-update</param>
    void SetGlobalAutoUpdate(bool enabled);

    /// <summary>
    /// Check if auto-update is enabled for an extension. Resolution order:
    /// per-extension runtime override → per-extension manifest value → global setting.
    /// </summary>
    bool IsAutoUpdateEnabled(string extensionId);

    /// <summary>
    /// Check whether scheduled (background) auto-update cycles are enabled.
    /// </summary>
    bool IsGlobalAutoUpdateEnabled();

    /// <summary>
    /// Start the background auto-update scheduler (no-op when already running).
    /// </summary>
    void StartAutoUpdate();

    /// <summary>
    /// Stop the background auto-update scheduler.
    /// </summary>
    void StopAutoUpdate();

    /// <summary>
    /// Uninstall an extension by ID.
    /// </summary>
    /// <param name="extensionId">Extension ID to uninstall</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>True if uninstallation succeeded</returns>
    Task<bool> UninstallExtensionAsync(string extensionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Activate (load) an installed extension. Uses the configured <see cref="IExtensionLoader"/>
    /// (registry-only by default; AssemblyLoadContext-based with the loader package).
    /// </summary>
    /// <param name="extensionId">Extension ID to activate</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task ActivateExtensionAsync(string extensionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deactivate (unload) a running extension.
    /// </summary>
    /// <param name="extensionId">Extension ID to deactivate</param>
    /// <param name="cancellationToken">Cancellation token</param>
    Task DeactivateExtensionAsync(string extensionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Event fired when extension update status changes
    /// </summary>
    event EventHandler<ExtensionUpdateEventArgs>? ExtensionUpdateStatusChanged;

    /// <summary>
    /// Event fired after a update-availability check completes
    /// (manual <see cref="CheckForUpdatesAsync"/> or a scheduled auto-update cycle).
    /// </summary>
    event EventHandler<ExtensionUpdatesCheckedEventArgs>? ExtensionUpdatesChecked;
}

/// <summary>
/// Event arguments for extension update status changes
/// </summary>
public class ExtensionUpdateEventArgs : EventArgs
{
    /// <summary>
    /// Extension ID
    /// </summary>
    public string ExtensionId { get; set; } = string.Empty;

    /// <summary>
    /// Extension name
    /// </summary>
    public string? ExtensionName { get; set; }

    /// <summary>
    /// Version the event refers to (available version for update events, rolled-back version for rollback events).
    /// </summary>
    public string? Version { get; set; }

    /// <summary>
    /// Update status
    /// </summary>
    public ExtensionUpdateStatus Status { get; set; }

    /// <summary>
    /// Lifecycle phase the status belongs to (download / install / uninstall / …),
    /// disambiguating statuses that are shared across phases.
    /// </summary>
    public ExtensionUpdatePhase Phase { get; set; } = ExtensionUpdatePhase.None;

    /// <summary>
    /// Error message if status is UpdateFailed
    /// </summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    /// Progress percentage (0-100)
    /// </summary>
    public int Progress { get; set; }
}

/// <summary>
/// Event arguments for a completed update-availability check.
/// </summary>
public class ExtensionUpdatesCheckedEventArgs : EventArgs
{
    /// <summary>Extensions with a newer compatible version available.</summary>
    public IReadOnlyList<ExtensionUpdateInfo> Updates { get; set; } = Array.Empty<ExtensionUpdateInfo>();
}
