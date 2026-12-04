using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;

namespace GeneralUpdate.Extension.Common.Models;

/// <summary>
/// Configuration options for GeneralExtensionHost
/// </summary>
public class ExtensionHostOptions
{
    /// <summary>
    /// Server base URL for extension API
    /// </summary>
    public string ServerUrl { get; set; } = string.Empty;

    public string Scheme { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// Host application version
    /// </summary>
    public string HostVersion { get; set; } = string.Empty;

    /// <summary>
    /// Directory path for storing extensions
    /// </summary>
    public string ExtensionsDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Optional path to catalog directory. If not specified, defaults to the extensions directory.
    /// Each extension will have its own subdirectory with a manifest.json file.
    /// </summary>
    public string? CatalogPath { get; set; }

    /// <summary>
    /// HTTP request timeout for the extension API client. Null keeps the platform default (100s).
    /// </summary>
    public TimeSpan? HttpTimeout { get; set; }

    /// <summary>
    /// Optional proxy for extension downloads/queries (e.g. "http://127.0.0.1:8080").
    /// Applied only when the host creates its own HttpClient (legacy constructor / builder default).
    /// </summary>
    public string? Proxy { get; set; }

    /// <summary>
    /// When false, the HTTP client ignores the operating-system proxy and connects directly
    /// (HttpClientHandler.UseProxy = false). Set this in environments where a system-wide proxy
    /// (e.g. v2rayN/Clash system-proxy mode) must not intercept extension-server traffic, or
    /// when the server is on localhost/intranet. Default: true (platform behavior — system
    /// proxy applies).
    /// </summary>
    public bool UseSystemProxy { get; set; } = true;

    /// <summary>
    /// User-Agent header sent with extension API requests. Null sends none.
    /// </summary>
    public string? UserAgent { get; set; }

    /// <summary>
    /// Maximum total uncompressed size (bytes) allowed when extracting an extension package.
    /// Guards against zip bombs. Default: 512 MB.
    /// </summary>
    public long MaxUncompressedBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>
    /// Maximum number of entries allowed in an extension package archive. Default: 4096.
    /// </summary>
    public int MaxArchiveEntries { get; set; } = 4096;

    /// <summary>
    /// Global default for downgrade protection. When false (default), updates to a version
    /// older than the installed one are refused with <see cref="ExtensionUpdateStatus.DowngradeBlocked"/>.
    /// Individual calls may override via <c>allowDowngrade</c>.
    /// </summary>
    public bool AllowDowngrade { get; set; } = false;

    /// <summary>
    /// Number of previous-version backups retained in the backup folder for manual rollback
    /// via <c>RollbackToAsync</c>. 0 disables rollback capability (backups deleted immediately
    /// after a successful install, matching legacy behavior). Default: 2.
    /// </summary>
    public int PreviousVersionBackupsToKeep { get; set; } = 2;

    /// <summary>
    /// Install each extension version into its own subdirectory ({name}/{version}/) instead of
    /// overwriting a shared directory ({name}/). Enables true version side-by-side layouts.
    /// Default: false (legacy layout).
    /// </summary>
    public bool SideBySideVersions { get; set; } = false;

    /// <summary>
    /// RSA public key (XML format) used to verify package signatures. Null disables signature
    /// verification. When set, packages whose metadata lacks a signature are rejected.
    /// </summary>
    public string? SigningPublicKey { get; set; }

    /// <summary>
    /// Enable the built-in automatic update scheduler. When true, the host periodically calls
    /// CheckForUpdatesAsync and updates extensions whose auto-update flag is enabled.
    /// Default: false.
    /// </summary>
    public bool AutoUpdateEnabled { get; set; } = false;

    /// <summary>
    /// Interval between automatic update checks. Default: 1 hour.
    /// </summary>
    public TimeSpan AutoUpdateCheckInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Persist auto-update settings (global + per-extension) to a settings file in the
    /// extensions directory so they survive restarts. Default: true.
    /// </summary>
    public bool PersistAutoUpdateSettings { get; set; } = true;

    /// <summary>
    /// Total attempts per extension download before the task fails. Retries resume from the
    /// partial file (HTTP Range) and back off exponentially. Default: 2. Set 1 to disable.
    /// </summary>
    public int DownloadRetryAttempts { get; set; } = 2;
}
