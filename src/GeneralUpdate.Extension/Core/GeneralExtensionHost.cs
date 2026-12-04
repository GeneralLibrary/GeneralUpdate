using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Download;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Communication;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension.Utilities;
using GeneralUpdate.Extension;
using Newtonsoft.Json;

using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;

namespace GeneralUpdate.Extension.Core;

/// <summary>
/// Main extension host implementation
/// </summary>
public class GeneralExtensionHost : IExtensionHost, IDisposable
{
    private readonly string _hostVersion;
    private readonly string _extensionsDirectory;
    private readonly string _backupDirectory;
    private readonly string _hostSettingsPath;
    private readonly ExtensionHostOptions _options;
    private readonly IExtensionHttpClient _httpClient;
    private readonly IVersionCompatibilityChecker _compatibilityChecker;
    private readonly IDownloadQueueManager _downloadQueue;
    private readonly bool _ownsDownloadQueue;
    private readonly IDependencyResolver _dependencyResolver;
    private readonly IPlatformMatcher _platformMatcher;
    private readonly IExtensionLifecycleHooks? _lifecycleHooks;
    private readonly IExtensionMetadataMapper? _metadataMapper;
    private readonly IExtensionLoader _loader;
    private readonly ConcurrentDictionary<string, bool> _autoUpdateSettings = new();
    private volatile bool _globalAutoUpdate;

    // Auto-update scheduler state
    private readonly object _schedulerLock = new();
    private readonly SemaphoreSlim _autoUpdateCycleGate = new SemaphoreSlim(1, 1);
    private readonly CancellationTokenSource _schedulerCts = new CancellationTokenSource();
    private Timer? _autoUpdateTimer;
    private bool _disposed;

    public IExtensionCatalog ExtensionCatalog { get; }

    public event EventHandler<ExtensionUpdateEventArgs>? ExtensionUpdateStatusChanged;

    public event EventHandler<ExtensionUpdatesCheckedEventArgs>? ExtensionUpdatesChecked;

    /// <summary>
    /// Initialize General Extension Host with injected dependencies
    /// </summary>
    /// <param name="options">Configuration options</param>
    /// <param name="httpClient">HTTP client for extension API</param>
    /// <param name="catalog">Extension catalog</param>
    /// <param name="compatibilityChecker">Version compatibility checker</param>
    /// <param name="downloadQueue">Download queue manager</param>
    /// <param name="dependencyResolver">Dependency resolver</param>
    /// <param name="platformMatcher">Platform matcher</param>
    /// <param name="lifecycleHooks">Optional lifecycle hooks for extension events</param>
    /// <param name="metadataMapper">Optional metadata mapper for DTO-to-domain conversion</param>
    /// <param name="loader">Optional extension loader; defaults to a registry-only loader (no assembly loading)</param>
    public GeneralExtensionHost(
        ExtensionHostOptions options,
        IExtensionHttpClient httpClient,
        IExtensionCatalog catalog,
        IVersionCompatibilityChecker compatibilityChecker,
        IDownloadQueueManager downloadQueue,
        IDependencyResolver dependencyResolver,
        IPlatformMatcher platformMatcher,
        IExtensionLifecycleHooks? lifecycleHooks = null,
        IExtensionMetadataMapper? metadataMapper = null,
        IExtensionLoader? loader = null)
    {
        if (options == null)
            throw new ArgumentNullException(nameof(options));

        _options = options;
        _hostVersion = options.HostVersion;
        _extensionsDirectory = options.ExtensionsDirectory;
        _backupDirectory = Path.Combine(options.ExtensionsDirectory, ".backup");
        _hostSettingsPath = Path.Combine(options.ExtensionsDirectory, "hostsettings.json");

        // Assign injected dependencies
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        ExtensionCatalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _compatibilityChecker = compatibilityChecker ?? throw new ArgumentNullException(nameof(compatibilityChecker));
        _downloadQueue = downloadQueue ?? throw new ArgumentNullException(nameof(downloadQueue));
        _dependencyResolver = dependencyResolver ?? throw new ArgumentNullException(nameof(dependencyResolver));
        _platformMatcher = platformMatcher ?? throw new ArgumentNullException(nameof(platformMatcher));
        _lifecycleHooks = lifecycleHooks;
        _metadataMapper = metadataMapper;
        _loader = loader ?? new RegistryExtensionLoader();

        Initialize();
        GeneralTracer.Info($"GeneralExtensionHost: initialized with DI. HostVersion={_hostVersion}, ExtensionsDirectory={_extensionsDirectory}");
    }

    /// <summary>
    /// Initialize General Extension Host (legacy constructor for backward compatibility)
    /// </summary>
    /// <param name="options">Configuration options for the extension host</param>
    public GeneralExtensionHost(ExtensionHostOptions options)
    {
        if (options == null)
            throw new ArgumentNullException(nameof(options));

        _options = options;
        _hostVersion = options.HostVersion;
        _extensionsDirectory = options.ExtensionsDirectory;
        _backupDirectory = Path.Combine(options.ExtensionsDirectory, ".backup");
        _hostSettingsPath = Path.Combine(options.ExtensionsDirectory, "hostsettings.json");

        // Create dependencies in the correct order
        _httpClient = new ExtensionHttpClient(options.ServerUrl, options.Scheme, options.Token, options.HttpTimeout, options.Proxy, options.UserAgent, options.UseSystemProxy);
        ExtensionCatalog = new ExtensionCatalog(options.CatalogPath ?? options.ExtensionsDirectory, options.SideBySideVersions);
        _compatibilityChecker = new VersionCompatibilityChecker();
        _downloadQueue = new DownloadQueueManager(3, completedTaskRetention: null, maxDownloadAttempts: options.DownloadRetryAttempts);
        _ownsDownloadQueue = true;
        _dependencyResolver = new DependencyResolver(ExtensionCatalog);
        _platformMatcher = new PlatformMatcher();
        _loader = new RegistryExtensionLoader();

        Initialize();
        GeneralTracer.Info($"GeneralExtensionHost: initialized (legacy). HostVersion={_hostVersion}, ExtensionsDirectory={_extensionsDirectory}, ServerUrl={options.ServerUrl}");
    }

    private void Initialize()
    {
        // Wire up events
        _downloadQueue.DownloadStatusChanged += OnDownloadStatusChanged;

        // Wire download handler so the queue can perform actual downloads
        _downloadQueue.DownloadHandler = (id, path, progress, ct) =>
            _httpClient.DownloadExtensionAsync(id, path, progress, ct);

        // Ensure directories exist
        Directory.CreateDirectory(_extensionsDirectory);
        Directory.CreateDirectory(_backupDirectory);

        // Load persisted global auto-update setting before installing defaults
        LoadPersistedSettings();

        // Load installed extensions
        ExtensionCatalog.LoadInstalledExtensions();

        if (_options.AutoUpdateEnabled)
        {
            StartAutoUpdate();
        }
    }

    #region Query

    public async Task<HttpResponseDTO<PagedResultDTO<ExtensionDTO>>> QueryExtensionsAsync(ExtensionQueryDTO query, CancellationToken cancellationToken = default)
    {
        if (query == null) throw new ArgumentNullException(nameof(query));
        GeneralTracer.Info($"GeneralExtensionHost.QueryExtensionsAsync: querying extensions. ExtensionId={query.Id}");
        try
        {
            var result = await _httpClient.QueryExtensionsAsync(query, cancellationToken);
            GeneralTracer.Info($"GeneralExtensionHost.QueryExtensionsAsync: query completed. Code={result?.Code}, ItemCount={result?.Body?.Items?.Count() ?? 0}");
            return result ?? new HttpResponseDTO<PagedResultDTO<ExtensionDTO>> { Message = "Null response from HTTP client." };
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("GeneralExtensionHost.QueryExtensionsAsync: exception occurred during extension query.", ex);
            throw;
        }
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<ExtensionDTO> QueryAllExtensionsAsync(ExtensionQueryDTO? query = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var baseQuery = query ?? new ExtensionQueryDTO();
        var pageSize = baseQuery.PageSize <= 0 ? 100 : baseQuery.PageSize;
        var pageNumber = baseQuery.PageNumber <= 0 ? 1 : baseQuery.PageNumber;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pageQuery = CloneQuery(baseQuery, pageNumber, pageSize);
            var response = await _httpClient.QueryExtensionsAsync(pageQuery, cancellationToken);
            var body = response.Body;
            var items = body?.Items?.ToList();

            if (items == null || items.Count == 0)
            {
                if (pageNumber == 1 && !string.IsNullOrEmpty(response.Message))
                {
                    GeneralTracer.Warn($"GeneralExtensionHost.QueryAllExtensionsAsync: no items returned. {response.Message}");
                }
                yield break;
            }

            foreach (var item in items)
            {
                yield return item;
            }

            if (items.Count < pageSize)
            {
                yield break;
            }

            var total = body!.TotalCount;
            if (total > 0 && items.Count >= total)
            {
                yield break;
            }

            pageNumber++;
        }
    }

    private static ExtensionQueryDTO CloneQuery(ExtensionQueryDTO source, int pageNumber, int pageSize)
    {
        return new ExtensionQueryDTO
        {
            Id = source.Id,
            Name = source.Name,
            Version = source.Version,
            Status = source.Status,
            BeginDate = source.BeginDate,
            EndDate = source.EndDate,
            Publisher = source.Publisher,
            Category = source.Category,
            Platform = source.Platform,
            HostVersion = source.HostVersion,
            IsPreRelease = source.IsPreRelease,
            PageNumber = pageNumber,
            PageSize = pageSize
        };
    }

    #endregion

    #region Download

    /// <inheritdoc/>
    public async Task<bool> DownloadExtensionAsync(string extensionId, string savePath, CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"GeneralExtensionHost.DownloadExtensionAsync: queueing download. ExtensionId={extensionId}, SavePath={savePath}");

        if (_downloadQueue.GetTask(extensionId) is { } active &&
            (active.Status == ExtensionUpdateStatus.Queued || active.Status == ExtensionUpdateStatus.Updating))
        {
            GeneralTracer.Warn($"GeneralExtensionHost.DownloadExtensionAsync: duplicate download rejected. ExtensionId={extensionId}");
            throw new InvalidOperationException($"A download for extension '{extensionId}' is already in progress.");
        }

        var task = new DownloadTask
        {
            Extension = new ExtensionMetadata { Id = extensionId },
            SavePath = savePath
        };

        _downloadQueue.Enqueue(task);

        using (cancellationToken.Register(() =>
        {
            GeneralTracer.Info($"GeneralExtensionHost.DownloadExtensionAsync: cancellation requested. ExtensionId={extensionId}");
            _downloadQueue.CancelTask(extensionId);
        }))
        {
            var success = await task.Completion.Task;
            GeneralTracer.Info($"GeneralExtensionHost.DownloadExtensionAsync: download finished with result={success}. ExtensionId={extensionId}");
            return success;
        }
    }

    /// <inheritdoc/>
    public void CancelDownload(string extensionId)
    {
        _downloadQueue.CancelTask(extensionId);
    }

    private void OnDownloadStatusChanged(object? sender, DownloadTaskEventArgs e)
    {
        ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
        {
            ExtensionId = e.Task.Extension.Id,
            ExtensionName = e.Task.Extension.Name,
            Status = e.Task.Status,
            Phase = ExtensionUpdatePhase.Download,
            Progress = e.Task.Progress,
            ErrorMessage = e.Task.ErrorMessage
        });
    }

    #endregion

    #region Update

    /// <inheritdoc/>
    public Task<bool> UpdateExtensionAsync(string extensionId, bool allowDowngrade = false, CancellationToken cancellationToken = default)
    {
        return UpdateExtensionCoreAsync(extensionId, new HashSet<string>(StringComparer.OrdinalIgnoreCase), allowDowngrade, cancellationToken);
    }

    /// <summary>
    /// Core update pipeline. <paramref name="inFlight"/> guards the dependency-install recursion
    /// against circular dependency graphs (which would otherwise recurse until stack overflow).
    /// </summary>
    private async Task<bool> UpdateExtensionCoreAsync(
        string extensionId,
        HashSet<string> inFlight,
        bool allowDowngrade,
        CancellationToken cancellationToken)
    {
        GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: starting extension update. ExtensionId={extensionId}");

        if (!inFlight.Add(extensionId))
        {
            GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: circular dependency detected at ExtensionId={extensionId}.");
            throw new InvalidOperationException($"Circular dependency detected while installing '{extensionId}'.");
        }

        try
        {
            // Notify queued
            ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
            {
                ExtensionId = extensionId,
                Status = ExtensionUpdateStatus.Queued,
                Phase = ExtensionUpdatePhase.None
            });

            // Query for the latest version
            var query = new ExtensionQueryDTO
            {
                Id = extensionId
            };

            GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: querying server for extension metadata. ExtensionId={extensionId}");
            var response = await QueryExtensionsAsync(query, cancellationToken);
            if (response.Body?.Items == null)
            {
                GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: server returned null items for ExtensionId={extensionId}.");
                throw new InvalidOperationException("Failed to query extension from server");
            }

            var serverExtension = response.Body.Items.FirstOrDefault(e => string.Equals(e.Id, extensionId));
            if (serverExtension == null)
            {
                GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: extension not found on server. ExtensionId={extensionId}");
                throw new InvalidOperationException($"Extension {extensionId} not found on server");
            }

            // Convert DTO to metadata (use injected mapper if available, fallback to static)
            var metadata = _metadataMapper != null
                ? _metadataMapper.ToMetadata(serverExtension)
                : ToMetadata(serverExtension);
            GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: metadata resolved. Name={metadata.Name}, Version={metadata.Version}");

            // Downgrade protection: skip when the installed version is already the newest.
            var installed = ExtensionCatalog.GetInstalledExtensionById(extensionId);
            var effectiveAllowDowngrade = allowDowngrade || _options.AllowDowngrade;
            if (installed != null && !string.IsNullOrWhiteSpace(installed.Version))
            {
                var comparison = Semver.Compare(metadata.Version, installed.Version);
                if (comparison == 0)
                {
                    GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: already up to date (version {installed.Version}). ExtensionId={extensionId}");
                    ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
                    {
                        ExtensionId = extensionId,
                        ExtensionName = installed.Name,
                        Version = installed.Version,
                        Status = ExtensionUpdateStatus.AlreadyUpToDate,
                        Phase = ExtensionUpdatePhase.None
                    });
                    return true;
                }

                if (comparison < 0 && !effectiveAllowDowngrade)
                {
                    GeneralTracer.Warn($"GeneralExtensionHost.UpdateExtensionAsync: downgrade blocked (server {metadata.Version} < installed {installed.Version}). ExtensionId={extensionId}");
                    ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
                    {
                        ExtensionId = extensionId,
                        ExtensionName = installed.Name,
                        Version = metadata.Version,
                        Status = ExtensionUpdateStatus.DowngradeBlocked,
                        Phase = ExtensionUpdatePhase.None
                    });
                    return false;
                }
            }

            // Check compatibility
            if (!IsExtensionCompatible(metadata))
            {
                GeneralTracer.Warn($"GeneralExtensionHost.UpdateExtensionAsync: extension not compatible with host version={_hostVersion}. ExtensionId={extensionId}");
                throw new InvalidOperationException($"Extension {extensionId} is not compatible with host version {_hostVersion}");
            }

            // Check platform support
            if (!_platformMatcher.IsCurrentPlatformSupported(metadata))
            {
                GeneralTracer.Warn($"GeneralExtensionHost.UpdateExtensionAsync: extension does not support current platform. ExtensionId={extensionId}");
                throw new InvalidOperationException($"Extension {extensionId} does not support current platform");
            }

            // Resolve and download dependencies using the dependency resolver.
            // Version constraints use the "id@range" syntax (see VersionRange).
            var invalidRanges = new List<string>();
            var depRefs = DependencyRef.ParseMany(metadata.DependencyList, invalidRanges);
            foreach (var invalid in invalidRanges)
            {
                GeneralTracer.Warn($"GeneralExtensionHost.UpdateExtensionAsync: invalid dependency constraint '{invalid}' (installing latest instead). ExtensionId={extensionId}");
            }

            if (depRefs.Count > 0)
            {
                GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: resolving {depRefs.Count} dependency/ies for ExtensionId={extensionId}");

                var sortedDeps = _dependencyResolver.GetTransitiveDependencies(depRefs.Select(d => d.Id).ToList());

                GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: {sortedDeps.Count} dependencies in install order (with transitive closure)");

                foreach (var dep in sortedDeps)
                {
                    var depRef = depRefs.FirstOrDefault(r => string.Equals(r.Id, dep, StringComparison.OrdinalIgnoreCase));
                    var depInstalled = ExtensionCatalog.GetInstalledExtensionById(dep);
                    var depNeedsInstall = depInstalled == null ||
                                          (depRef?.Range != null && !depRef.Range.IsSatisfiedBy(depInstalled.Version));

                    if (depNeedsInstall)
                    {
                        GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: installing dependency dep={dep}" +
                                           (depRef?.Range != null ? $" (constraint {depRef.Range})" : string.Empty));

                        var depSuccess = await UpdateExtensionCoreAsync(dep, inFlight, effectiveAllowDowngrade, cancellationToken);
                        if (!depSuccess)
                        {
                            // The dependency's failure is already logged and evented by the
                            // recursive call. Installing the parent without it would leave a
                            // broken extension in the catalog.
                            throw new InvalidOperationException($"Dependency '{dep}' failed to install; aborting installation of extension '{extensionId}'.");
                        }

                        // When a version constraint was requested, make sure the installed
                        // dependency version actually satisfies it.
                        if (depRef?.Range != null)
                        {
                            var nowInstalled = ExtensionCatalog.GetInstalledExtensionById(dep);
                            if (nowInstalled == null || !depRef.Range.IsSatisfiedBy(nowInstalled.Version))
                            {
                                throw new InvalidOperationException(
                                    $"Dependency '{dep}' version '{nowInstalled?.Version}' does not satisfy constraint '{depRef.Range}'; aborting installation of extension '{extensionId}'.");
                            }
                        }
                    }
                    else
                    {
                        GeneralTracer.Debug($"GeneralExtensionHost.UpdateExtensionAsync: dependency already installed. dep={dep}");
                    }
                }
            }

            // Download extension. Name/Version/Format are server-controlled — sanitize before
            // they hit the filesystem (a malicious server must not steer the save path).
            var safeName = SanitizeName(metadata.Name ?? extensionId);
            var safeVersion = SanitizeName(string.IsNullOrWhiteSpace(metadata.Version) ? "0.0.0" : metadata.Version!);
            var safeFormat = SanitizeFileExtension(metadata.Format);
            var fileName = $"{safeName}_{safeVersion}{safeFormat}";
            var savePath = Path.Combine(_extensionsDirectory, fileName);

            GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: downloading extension package. SavePath={savePath}");
            var downloaded = await DownloadExtensionAsync(extensionId, savePath, cancellationToken);
            if (!downloaded)
            {
                GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: download failed for ExtensionId={extensionId}.");
                throw new InvalidOperationException("Failed to download extension");
            }

            // Verify SHA256 hash of downloaded package (if hash is provided)
            if (!string.IsNullOrWhiteSpace(metadata.Hash))
            {
                GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: verifying SHA256 hash for ExtensionId={extensionId}.");
                var actualHash = await ComputeFileSha256Async(savePath);
                if (!string.Equals(actualHash, metadata.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: hash mismatch for ExtensionId={extensionId}. Expected={metadata.Hash}, Actual={actualHash}");
                    SafeDeleteFile(savePath);
                    throw new InvalidOperationException($"SHA256 hash verification failed for extension {extensionId}");
                }
                GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: SHA256 hash verified for ExtensionId={extensionId}.");
            }

            // Verify package signature (when a signing public key is configured)
            var signingKey = _options.SigningPublicKey;
            if (!string.IsNullOrWhiteSpace(signingKey))
            {
                if (string.IsNullOrWhiteSpace(metadata.Signature))
                {
                    SafeDeleteFile(savePath);
                    throw new InvalidOperationException($"Package signature is missing for extension {extensionId} but signature verification is enforced.");
                }

                if (!PackageSignatureVerifier.Verify(savePath, metadata.Signature!, signingKey, out var signatureError))
                {
                    GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: signature verification failed for ExtensionId={extensionId}. {signatureError}");
                    SafeDeleteFile(savePath);
                    throw new InvalidOperationException($"Package signature verification failed for extension {extensionId}");
                }
                GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: package signature verified for ExtensionId={extensionId}.");
            }

            // Install extension (registers manifest + handles backup/rollback internally)
            GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: installing extension package. Path={savePath}");
            var installSuccess = await InstallPackageCoreAsync(savePath, metadata, rollbackOnFailure: true, cancellationToken);
            if (!installSuccess)
            {
                GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: installation failed for ExtensionId={extensionId}.");
                throw new InvalidOperationException("Failed to install extension");
            }

            // Server metadata carries authoritative UploadTime — only stamp when absent.
            metadata.UploadTime ??= DateTime.UtcNow;

            // Notify success
            ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
            {
                ExtensionId = extensionId,
                ExtensionName = metadata.Name,
                Version = metadata.Version,
                Status = ExtensionUpdateStatus.UpdateSuccessful,
                Phase = ExtensionUpdatePhase.None,
                Progress = 100
            });

            GeneralTracer.Info($"GeneralExtensionHost.UpdateExtensionAsync: extension update completed successfully. ExtensionId={extensionId}");
            return true;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionAsync: exception during extension update. ExtensionId={extensionId}", ex);
            // Notify failure
            ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
            {
                ExtensionId = extensionId,
                Status = ExtensionUpdateStatus.UpdateFailed,
                Phase = ExtensionUpdatePhase.None,
                ErrorMessage = ex.Message
            });

            return false;
        }
        finally
        {
            inFlight.Remove(extensionId);
        }
    }

    /// <inheritdoc/>
    public async Task<Dictionary<string, bool>> UpdateExtensionsAsync(IEnumerable<string> extensionIds, CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, bool>();

        foreach (var extensionId in extensionIds)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var success = await UpdateExtensionAsync(extensionId, cancellationToken: cancellationToken);
                results[extensionId] = success;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                GeneralTracer.Error($"GeneralExtensionHost.UpdateExtensionsAsync: bulk update failed for ExtensionId={extensionId}.", ex);
                results[extensionId] = false;
            }
        }

        return results;
    }

    #endregion

    #region Install

    /// <inheritdoc/>
    public Task<bool> InstallExtensionAsync(string extensionPath, bool rollbackOnFailure = true, CancellationToken cancellationToken = default)
    {
        return InstallFromLocalAsync(extensionPath, expectedSha256: null, rollbackOnFailure, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> InstallFromLocalAsync(
        string extensionPath,
        string? expectedSha256 = null,
        bool rollbackOnFailure = true,
        CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"GeneralExtensionHost.InstallFromLocalAsync: installing local package. Path={extensionPath}, VerifyHash={expectedSha256 != null}");

        if (!File.Exists(extensionPath))
        {
            // Preserve the legacy InstallExtensionAsync contract: a missing file is a
            // plain "false" result, not an exception.
            GeneralTracer.Error($"GeneralExtensionHost.InstallFromLocalAsync: extension file not found. Path={extensionPath}");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actualHash = await ComputeFileSha256Async(extensionPath);
            if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                GeneralTracer.Error($"GeneralExtensionHost.InstallFromLocalAsync: hash mismatch. Expected={expectedSha256}, Actual={actualHash}");
                throw new InvalidOperationException("SHA256 hash verification failed for the local extension package.");
            }
            GeneralTracer.Info("GeneralExtensionHost.InstallFromLocalAsync: package hash verified.");
        }

        return await InstallPackageCoreAsync(extensionPath, knownMetadata: null, rollbackOnFailure, cancellationToken);
    }

    /// <summary>
    /// Shared install pipeline: backup → extract (with limits + Zip Slip protection) →
    /// resolve metadata (zip manifest &gt; known metadata &gt; file-name derived) →
    /// register in catalog → prune backups → lifecycle hooks.
    /// </summary>
    /// <param name="extensionPath">Path to the .zip package.</param>
    /// <param name="knownMetadata">Server metadata when installing after a download; null for local installs.</param>
    /// <param name="rollbackOnFailure">Restore previous version on failure.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task<bool> InstallPackageCoreAsync(
        string extensionPath,
        ExtensionMetadata? knownMetadata,
        bool rollbackOnFailure,
        CancellationToken cancellationToken)
    {
        string? backupPath = null;
        string? extractedExtensionDir = null;
        GeneralTracer.Info($"GeneralExtensionHost.InstallPackageCoreAsync: starting installation. Path={extensionPath}, RollbackOnFailure={rollbackOnFailure}");

        try
        {
            // Validate extension file exists
            if (!File.Exists(extensionPath))
            {
                GeneralTracer.Error($"GeneralExtensionHost.InstallPackageCoreAsync: extension file not found. Path={extensionPath}");
                throw new FileNotFoundException("Extension file not found", extensionPath);
            }

            // Validate it's a zip file
            if (!extensionPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                GeneralTracer.Error($"GeneralExtensionHost.InstallPackageCoreAsync: extension file is not a .zip. Path={extensionPath}");
                throw new InvalidOperationException("Extension file must be a .zip file");
            }

            // Parse "name_version" from the package file name
            var (extensionName, versionFromFileName) = ParsePackageFileName(extensionPath);

            // Known server metadata wins over file-name-derived values
            if (knownMetadata != null)
            {
                if (!string.IsNullOrWhiteSpace(knownMetadata.Name)) extensionName = knownMetadata.Name!;
                if (!string.IsNullOrWhiteSpace(knownMetadata.Version)) versionFromFileName = knownMetadata.Version;
            }

            // Invoke lifecycle hook: before install
            if (_lifecycleHooks != null)
            {
                var tempMeta = new ExtensionMetadata { Id = knownMetadata?.Id ?? extensionName, Name = extensionName };
                var canInstall = await _lifecycleHooks.OnBeforeInstallAsync(tempMeta, extensionPath);
                if (!canInstall)
                {
                    GeneralTracer.Info($"GeneralExtensionHost.InstallPackageCoreAsync: installation cancelled by lifecycle hook. Path={extensionPath}");
                    return false;
                }
            }

            // Determine target installation directory for this extension
            var targetExtensionDir = ResolveInstallDirectory(extensionName, versionFromFileName);
            extractedExtensionDir = targetExtensionDir;
            GeneralTracer.Info($"GeneralExtensionHost.InstallPackageCoreAsync: resolved extension name={extensionName}, version={versionFromFileName}, targetDir={targetExtensionDir}");

            // Create backup if extension already exists
            var existingExtension = ExtensionCatalog.GetInstalledExtensions()
                .FirstOrDefault(e => string.Equals(e.Name, extensionName, StringComparison.OrdinalIgnoreCase));

            if (existingExtension != null && rollbackOnFailure && Directory.Exists(targetExtensionDir))
            {
                backupPath = CreateBackup(extensionName, existingExtension.Version);
            }

            // Remove existing extension directory if it exists
            if (Directory.Exists(targetExtensionDir))
            {
                GeneralTracer.Info($"GeneralExtensionHost.InstallPackageCoreAsync: removing existing installation at {targetExtensionDir}");
                Directory.Delete(targetExtensionDir, true);
            }

            // Create target directory
            Directory.CreateDirectory(targetExtensionDir);

            // Extract the zip file (Zip Slip protection + size/entry limits)
            GeneralTracer.Info($"GeneralExtensionHost.InstallPackageCoreAsync: extracting package to {targetExtensionDir}");
            await SafeExtractZipAsync(extensionPath, targetExtensionDir, _options.MaxArchiveEntries, _options.MaxUncompressedBytes);
            GeneralTracer.Info("GeneralExtensionHost.InstallPackageCoreAsync: extraction completed successfully.");

            // Resolve final metadata. In the update flow the server metadata is authoritative
            // (it carries Id/Hash/Signature/UploadTime the package manifest doesn't have);
            // for local installs the manifest inside the package wins; file-name-derived
            // values are the last fallback. The catalog entry is ALWAYS written so local
            // installs survive restarts (LoadInstalledExtensions reads manifest.json).
            var zipManifest = await LoadManifestFromDirectoryAsync(targetExtensionDir);
            var finalMetadata = knownMetadata ?? zipManifest ?? new ExtensionMetadata();
            finalMetadata.Name = !string.IsNullOrWhiteSpace(finalMetadata.Name) ? finalMetadata.Name : extensionName;
            finalMetadata.Id = !string.IsNullOrWhiteSpace(finalMetadata.Id) ? finalMetadata.Id : (knownMetadata?.Id ?? extensionName);
            finalMetadata.Version = !string.IsNullOrWhiteSpace(finalMetadata.Version) ? finalMetadata.Version : versionFromFileName;
            finalMetadata.UploadTime ??= DateTime.UtcNow;
            // Preserve the user's per-extension auto-update choice across updates
            finalMetadata.AutoUpdate ??= existingExtension?.AutoUpdate;

            ExtensionCatalog.AddOrUpdateInstalledExtension(finalMetadata);
            GeneralTracer.Info($"GeneralExtensionHost.InstallPackageCoreAsync: extension installed and registered. Name={finalMetadata.Name}, Version={finalMetadata.Version}, Id={finalMetadata.Id}");

            // Retain previous-version backups for manual rollback
            if (backupPath != null)
            {
                PruneBackups(extensionName);
            }

            // Invoke lifecycle hook: after install
            if (_lifecycleHooks != null)
            {
                await _lifecycleHooks.OnAfterInstallAsync(finalMetadata);
            }

            ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
            {
                ExtensionId = finalMetadata.Id,
                ExtensionName = finalMetadata.Name,
                Version = finalMetadata.Version,
                Status = ExtensionUpdateStatus.UpdateSuccessful,
                Phase = ExtensionUpdatePhase.Install,
                Progress = 100
            });

            return true;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"GeneralExtensionHost.InstallPackageCoreAsync: installation failed for path={extensionPath}.", ex);

            // With no previous version to roll back to, remove the partial extraction so a
            // failed install never leaves half-installed content behind.
            if (rollbackOnFailure && backupPath == null && extractedExtensionDir != null && Directory.Exists(extractedExtensionDir))
            {
                try
                {
                    Directory.Delete(extractedExtensionDir, true);
                }
                catch (Exception cleanupEx)
                {
                    GeneralTracer.Warn($"GeneralExtensionHost.InstallPackageCoreAsync: failed to clean up partial extraction. {cleanupEx.Message}");
                }
            }

            // Rollback on failure
            if (rollbackOnFailure && backupPath != null && Directory.Exists(backupPath))
            {
                GeneralTracer.Warn("GeneralExtensionHost.InstallPackageCoreAsync: attempting rollback from backup.");
                try
                {
                    // Remove failed installation
                    if (extractedExtensionDir != null && Directory.Exists(extractedExtensionDir))
                    {
                        Directory.Delete(extractedExtensionDir, true);
                    }

                    // Restore from backup
                    if (extractedExtensionDir != null)
                    {
                        CopyDirectory(backupPath, extractedExtensionDir);
                    }

                    // Keep the backup — it documents the retained previous version
                    // (PruneBackups bounds retention); legacy behavior deleted it here.
                    GeneralTracer.Info("GeneralExtensionHost.InstallPackageCoreAsync: rollback completed successfully.");
                }
                catch (Exception rollbackEx)
                {
                    GeneralTracer.Error("GeneralExtensionHost.InstallPackageCoreAsync: rollback also failed.", rollbackEx);
                }
            }

            return false;
        }
    }

    private static async Task<ExtensionMetadata?> LoadManifestFromDirectoryAsync(string directory)
    {
        try
        {
            var manifestPath = Path.Combine(directory, "manifest.json");
            if (!File.Exists(manifestPath)) return null;
            // netstandard2.0 has no File.ReadAllTextAsync — manifest files are small.
            var json = File.ReadAllText(manifestPath);
            var metadata = JsonConvert.DeserializeObject<ExtensionMetadata>(json);
            return string.IsNullOrEmpty(metadata?.Id) ? null : metadata;
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"InstallPackageCoreAsync: package manifest could not be parsed. {ex.Message}");
            return null;
        }
    }

    private static (string Name, string? Version) ParsePackageFileName(string extensionPath)
    {
        var fileName = Path.GetFileNameWithoutExtension(extensionPath);
        var extensionName = fileName;
        string? version = null;

        // Try to parse extension name if it follows pattern "name_version"
        var underscoreIndex = fileName.LastIndexOf('_');
        if (underscoreIndex > 0)
        {
            extensionName = fileName.Substring(0, underscoreIndex);
            var versionCandidate = fileName.Substring(underscoreIndex + 1);
            if (Semver.IsValid(versionCandidate))
            {
                version = versionCandidate;
            }
            else
            {
                // The suffix is not a version — it's part of the name.
                extensionName = fileName;
            }
        }

        return (extensionName, version);
    }

    /// <summary>
    /// Computes the install directory for an extension. With <see cref="ExtensionHostOptions.SideBySideVersions"/>
    /// enabled each version gets its own subdirectory ({name}/{version}/). The name is sanitized to
    /// match the directory names written by <see cref="ExtensionCatalog"/>.
    /// </summary>
    private string ResolveInstallDirectory(string extensionName, string? version)
    {
        var safeName = SanitizeName(extensionName);
        var baseDir = Path.Combine(_extensionsDirectory, safeName);
        if (_options.SideBySideVersions && !string.IsNullOrWhiteSpace(version))
        {
            return Path.Combine(baseDir, SanitizeName(version!));
        }
        return baseDir;
    }

    #endregion

    #region Backup / Rollback

    /// <summary>
    /// Copies the current installation into the backup folder.
    /// Naming: {name}_{version}_{yyyyMMddHHmmss} (version omitted when unknown).
    /// </summary>
    private string CreateBackup(string extensionName, string? version)
    {
        var targetExtensionDir = ResolveInstallDirectory(extensionName, version);
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var versionPart = string.IsNullOrWhiteSpace(version) ? string.Empty : $"{SanitizeName(version!)}_";
        var backupPath = Path.Combine(_backupDirectory, $"{SanitizeName(extensionName)}_{versionPart}{timestamp}");

        GeneralTracer.Info($"GeneralExtensionHost: backing up existing installation to {backupPath}");
        Directory.CreateDirectory(_backupDirectory);
        CopyDirectory(targetExtensionDir, backupPath);
        GeneralTracer.Info("GeneralExtensionHost: backup created successfully.");
        return backupPath;
    }

    /// <summary>
    /// Keeps only the newest <see cref="ExtensionHostOptions.PreviousVersionBackupsToKeep"/> backups
    /// for the given extension (0 = delete immediately after install, matching legacy behavior).
    /// </summary>
    private void PruneBackups(string extensionName)
    {
        try
        {
            var keep = _options.PreviousVersionBackupsToKeep;
            var prefix = SanitizeName(extensionName) + "_";
            var backups = Directory.GetDirectories(_backupDirectory)
                .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.Ordinal))
                .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal) // timestamp suffix sorts chronologically
                .ToList();

            for (var i = keep; i < backups.Count; i++)
            {
                GeneralTracer.Debug($"GeneralExtensionHost: pruning old backup {backups[i]}");
                Directory.Delete(backups[i], true);
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralExtensionHost: backup pruning failed. {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public async Task<bool> RollbackToAsync(string extensionId, string? version = null, CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"GeneralExtensionHost.RollbackToAsync: rolling back extension. ExtensionId={extensionId}, TargetVersion={version ?? "(latest retained)"}");

        var current = ExtensionCatalog.GetInstalledExtensionById(extensionId);
        if (current == null)
        {
            GeneralTracer.Warn($"GeneralExtensionHost.RollbackToAsync: extension not installed. ExtensionId={extensionId}");
            return false;
        }

        var extensionName = !string.IsNullOrWhiteSpace(current.Name) ? current.Name! : extensionId;

        ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
        {
            ExtensionId = extensionId,
            ExtensionName = extensionName,
            Version = version,
            Status = ExtensionUpdateStatus.Queued,
            Phase = ExtensionUpdatePhase.Rollback
        });

        try
        {
            // A loaded extension pins its files — unload it first or the directory swap fails.
            await UnloadIfLoadedAsync(extensionId, cancellationToken);

            if (_options.SideBySideVersions)
            {
                if (string.IsNullOrWhiteSpace(version))
                {
                    GeneralTracer.Warn("GeneralExtensionHost.RollbackToAsync: an explicit version is required in side-by-side mode.");
                    return false;
                }

                var versionDir = ResolveInstallDirectory(extensionName, version);
                if (!Directory.Exists(versionDir))
                {
                    GeneralTracer.Warn($"GeneralExtensionHost.RollbackToAsync: version directory not found. Path={versionDir}");
                    return false;
                }

                var manifest = await LoadManifestFromDirectoryAsync(versionDir);
                if (manifest == null)
                {
                    GeneralTracer.Warn($"GeneralExtensionHost.RollbackToAsync: target version has no readable manifest. Path={versionDir}");
                    return false;
                }

                // Preserve runtime settings (auto-update) across the rollback
                manifest.AutoUpdate = current.AutoUpdate;
                ExtensionCatalog.AddOrUpdateInstalledExtension(manifest);

                GeneralTracer.Info($"GeneralExtensionHost.RollbackToAsync: activated version {version} for ExtensionId={extensionId}.");
            }
            else
            {
                var backup = FindRollbackBackup(extensionName, version);
                if (backup == null)
                {
                    GeneralTracer.Warn($"GeneralExtensionHost.RollbackToAsync: no retained backup found for ExtensionId={extensionId}" +
                                       (version != null ? $" version={version}" : string.Empty) + ".");
                    return false;
                }

                if (_lifecycleHooks != null)
                {
                    var canProceed = await _lifecycleHooks.OnBeforeInstallAsync(current, backup);
                    if (!canProceed)
                    {
                        GeneralTracer.Info("GeneralExtensionHost.RollbackToAsync: rollback cancelled by lifecycle hook.");
                        return false;
                    }
                }

                var targetDir = ResolveInstallDirectory(extensionName, null);
                if (Directory.Exists(targetDir))
                {
                    Directory.Delete(targetDir, true);
                }

                Directory.CreateDirectory(targetDir);
                CopyDirectory(backup, targetDir);

                // Restore the manifest from the backup (falls back to current entry with
                // restored version when the backup carries no manifest).
                var restored = await LoadManifestFromDirectoryAsync(targetDir) ?? current;
                if (string.IsNullOrWhiteSpace(version) && restored.Version == current.Version)
                {
                    // Derive the restored version from the backup directory name when possible.
                    restored.Version = ExtractVersionFromBackupName(backup) ?? restored.Version;
                }
                restored.AutoUpdate = current.AutoUpdate;
                restored.UploadTime ??= DateTime.UtcNow;
                ExtensionCatalog.AddOrUpdateInstalledExtension(restored);

                PruneBackups(extensionName);

                if (_lifecycleHooks != null)
                    await _lifecycleHooks.OnAfterInstallAsync(restored);

                version = restored.Version;
                GeneralTracer.Info($"GeneralExtensionHost.RollbackToAsync: restored version {restored.Version} for ExtensionId={extensionId}.");
            }

            ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
            {
                ExtensionId = extensionId,
                ExtensionName = extensionName,
                Version = version,
                Status = ExtensionUpdateStatus.UpdateSuccessful,
                Phase = ExtensionUpdatePhase.Rollback,
                Progress = 100
            });

            return true;
        }
        catch (Exception ex)
        {
            GeneralTracer.Error($"GeneralExtensionHost.RollbackToAsync: rollback failed for ExtensionId={extensionId}.", ex);
            ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
            {
                ExtensionId = extensionId,
                ExtensionName = extensionName,
                Version = version,
                Status = ExtensionUpdateStatus.UpdateFailed,
                Phase = ExtensionUpdatePhase.Rollback,
                ErrorMessage = ex.Message
            });
            return false;
        }
    }

    /// <summary>
    /// Locates the retained backup matching the requested version (or the most recent one).
    /// </summary>
    private string? FindRollbackBackup(string extensionName, string? version)
    {
        if (!Directory.Exists(_backupDirectory)) return null;

        var namePrefix = SanitizeName(extensionName) + "_";

        var candidates = Directory.GetDirectories(_backupDirectory)
            .Where(d => Path.GetFileName(d).StartsWith(namePrefix, StringComparison.Ordinal));

        if (!string.IsNullOrWhiteSpace(version))
        {
            var versionPrefix = namePrefix + SanitizeName(version!) + "_";
            candidates = candidates.Where(d => Path.GetFileName(d).StartsWith(versionPrefix, StringComparison.Ordinal));
        }

        return candidates
            .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>Extracts the version segment from a "{name}_{version}_{timestamp}" backup name, when present.</summary>
    private static string? ExtractVersionFromBackupName(string backupPath)
    {
        var name = Path.GetFileName(backupPath);
        var parts = name.Split('_');
        // {name...}_{version}_{ts}: timestamp is the last segment; version the one before (when it parses).
        if (parts.Length >= 3 && Semver.IsValid(parts[parts.Length - 2]))
        {
            return parts[parts.Length - 2];
        }
        return null;
    }

    #endregion

    #region Health scan

    /// <inheritdoc/>
    public Task<ExtensionScanReport> ScanAsync(bool repair = false, CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"GeneralExtensionHost.ScanAsync: scanning extensions directory. Repair={repair}");
        var report = new ExtensionScanReport();

        // Uses the live catalog state: a reload would silently drop entries whose install
        // directory (and with it the manifest) was wiped — exactly the "ghost" entries this
        // scan is meant to surface.
        var installedList = ExtensionCatalog.GetInstalledExtensions();
        report.InstalledCount = installedList.Count;

        var installedByDirectory = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var extension in installedList)
        {
            var name = SanitizeName(!string.IsNullOrWhiteSpace(extension.Name) ? extension.Name! : extension.Id);
            installedByDirectory.Add(name);
        }

        // 1. Catalog entries whose install directory is missing
        foreach (var extension in installedList)
        {
            var name = SanitizeName(!string.IsNullOrWhiteSpace(extension.Name) ? extension.Name! : extension.Id);
            var expectedDir = Path.Combine(_extensionsDirectory, name);
            if (!Directory.Exists(expectedDir))
            {
                var issue = AddIssue(report, extension.Id, expectedDir, ExtensionHealthIssueType.DirectoryMissing,
                    "Registered in the catalog but the install directory is missing.");
                if (repair)
                {
                    ExtensionCatalog.RemoveInstalledExtension(extension.Id);
                    issue.Repaired = true;
                    GeneralTracer.Info($"GeneralExtensionHost.ScanAsync: removed stale catalog entry. ExtensionId={extension.Id}");
                }
            }
        }

        // 2. Directories on disk without a catalog entry
        foreach (var dir in Directory.GetDirectories(_extensionsDirectory))
        {
            var dirName = Path.GetFileName(dir);
            if (string.Equals(dirName, ".backup", StringComparison.OrdinalIgnoreCase)) continue;
            if (installedByDirectory.Contains(dirName)) continue;

            // Valid manifest (root level or side-by-side version level) → adoptable orphan
            var manifest = TryReadManifestSync(dir);
            if (manifest == null)
            {
                foreach (var versionDir in Directory.GetDirectories(dir))
                {
                    manifest = TryReadManifestSync(versionDir);
                    if (manifest != null) break;
                }
            }

            if (manifest != null)
            {
                var issue = AddIssue(report, manifest.Id, dir, ExtensionHealthIssueType.AdoptedOrphan,
                    $"Orphan directory with a valid manifest (version {manifest.Version}); not present in the catalog.");
                if (repair)
                {
                    manifest.AutoUpdate ??= false;
                    ExtensionCatalog.AddOrUpdateInstalledExtension(manifest);
                    issue.Repaired = true;
                    GeneralTracer.Info($"GeneralExtensionHost.ScanAsync: adopted orphan extension '{manifest.Id}' into the catalog.");
                }
            }
            else
            {
                var issue = AddIssue(report, null, dir, ExtensionHealthIssueType.OrphanDirectory,
                    "Directory without a catalog entry or readable manifest.");
                if (repair)
                {
                    Directory.Delete(dir, true);
                    issue.Repaired = true;
                    GeneralTracer.Info($"GeneralExtensionHost.ScanAsync: deleted orphan directory {dir}.");
                }
            }
        }

        // 3. Leftover downloaded packages in the extensions root.
        // Packages modified within the freshness window are treated as in-flight downloads
        // and left alone — running a repair during an active download must not delete the file.
        var freshnessWindow = TimeSpan.FromMinutes(10);
        foreach (var file in Directory.GetFiles(_extensionsDirectory, "*.zip"))
        {
            var lastWrite = File.GetLastWriteTimeUtc(file);
            if (DateTime.UtcNow - lastWrite < freshnessWindow)
            {
                GeneralTracer.Debug($"GeneralExtensionHost.ScanAsync: skipping recent package (possible in-flight download): {file}");
                continue;
            }

            var issue = AddIssue(report, null, file, ExtensionHealthIssueType.LeftoverPackage,
                "Leftover extension package in the extensions root.");
            if (repair)
            {
                SafeDeleteFile(file);
                issue.Repaired = true;
            }
        }

        // 4. Backup folder retention
        if (Directory.Exists(_backupDirectory))
        {
            foreach (var group in Directory.GetDirectories(_backupDirectory)
                         .GroupBy(d => Path.GetFileName(d).Split('_')[0], StringComparer.OrdinalIgnoreCase))
            {
                var ordered = group.OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal).ToList();
                for (var i = _options.PreviousVersionBackupsToKeep; i < ordered.Count; i++)
                {
                    var issue = AddIssue(report, null, ordered[i], ExtensionHealthIssueType.OrphanBackup,
                        "Backup beyond the retention limit.");
                    if (repair)
                    {
                        Directory.Delete(ordered[i], true);
                        issue.Repaired = true;
                    }
                }
            }
        }

        GeneralTracer.Info($"GeneralExtensionHost.ScanAsync: scan complete. Issues={report.Issues.Count}, Healthy={report.IsHealthy}");
        return Task.FromResult(report);
    }

    private static ExtensionMetadata? TryReadManifestSync(string directory)
    {
        try
        {
            var manifestPath = Path.Combine(directory, "manifest.json");
            if (!File.Exists(manifestPath)) return null;
            var metadata = JsonConvert.DeserializeObject<ExtensionMetadata>(File.ReadAllText(manifestPath));
            return string.IsNullOrEmpty(metadata?.Id) ? null : metadata;
        }
        catch
        {
            return null;
        }
    }

    private static ExtensionHealthIssue AddIssue(
        ExtensionScanReport report,
        string? extensionId,
        string path,
        ExtensionHealthIssueType type,
        string details)
    {
        var issue = new ExtensionHealthIssue
        {
            ExtensionId = extensionId,
            Path = path,
            IssueType = type,
            Details = details
        };
        report.Issues.Add(issue);
        GeneralTracer.Warn($"GeneralExtensionHost.ScanAsync: {type} at {path}. {details}");
        return issue;
    }

    #endregion

    #region Check for updates

    /// <inheritdoc/>
    public async Task<List<ExtensionUpdateInfo>> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info("GeneralExtensionHost.CheckForUpdatesAsync: checking for available updates.");

        var installedList = ExtensionCatalog.GetInstalledExtensions();
        var serverById = new Dictionary<string, ExtensionDTO>(StringComparer.OrdinalIgnoreCase);

        await foreach (var dto in QueryAllExtensionsAsync(new ExtensionQueryDTO { PageSize = 100 }, cancellationToken))
        {
            if (!string.IsNullOrEmpty(dto.Id))
            {
                serverById[dto.Id] = dto;
            }
        }

        var updates = new List<ExtensionUpdateInfo>();

        foreach (var installed in installedList)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!serverById.TryGetValue(installed.Id, out var dto))
            {
                GeneralTracer.Debug($"GeneralExtensionHost.CheckForUpdatesAsync: not present on server. ExtensionId={installed.Id}");
                continue;
            }

            if (dto.Status == false)
            {
                GeneralTracer.Debug($"GeneralExtensionHost.CheckForUpdatesAsync: disabled on server. ExtensionId={installed.Id}");
                continue;
            }

            if (Semver.Compare(dto.Version, installed.Version) <= 0)
            {
                continue;
            }

            var metadata = _metadataMapper != null ? _metadataMapper.ToMetadata(dto) : ToMetadata(dto);
            var compatible = IsExtensionCompatible(metadata) && _platformMatcher.IsCurrentPlatformSupported(metadata);
            if (!compatible)
            {
                GeneralTracer.Info($"GeneralExtensionHost.CheckForUpdatesAsync: newer version {dto.Version} is not compatible; skipped. ExtensionId={installed.Id}");
                continue;
            }

            updates.Add(new ExtensionUpdateInfo
            {
                ExtensionId = installed.Id,
                ExtensionName = installed.Name,
                InstalledVersion = installed.Version,
                AvailableVersion = dto.Version,
                FileSize = dto.FileSize,
                Description = dto.Description,
                Available = dto,
                IsCompatible = true
            });

            GeneralTracer.Info($"GeneralExtensionHost.CheckForUpdatesAsync: update available. ExtensionId={installed.Id}, Installed={installed.Version}, Available={dto.Version}");
        }

        ExtensionUpdatesChecked?.Invoke(this, new ExtensionUpdatesCheckedEventArgs { Updates = updates });
        GeneralTracer.Info($"GeneralExtensionHost.CheckForUpdatesAsync: found {updates.Count} update(s).");
        return updates;
    }

    #endregion

    #region Check & apply updates

    /// <inheritdoc/>
    public async Task<Dictionary<string, bool>> CheckAndApplyUpdatesAsync(bool respectAutoUpdateFlags = true, CancellationToken cancellationToken = default)
    {
        var updates = await CheckForUpdatesAsync(cancellationToken);
        var results = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        foreach (var update in updates)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (respectAutoUpdateFlags && !IsAutoUpdateEnabled(update.ExtensionId))
            {
                GeneralTracer.Debug($"GeneralExtensionHost.CheckAndApplyUpdatesAsync: auto-update disabled for ExtensionId={update.ExtensionId}; skipping.");
                continue;
            }

            try
            {
                results[update.ExtensionId] = await UpdateExtensionAsync(
                    update.ExtensionId,
                    allowDowngrade: _options.AllowDowngrade,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                // One failing extension must not stop the remaining updates.
                GeneralTracer.Error($"GeneralExtensionHost.CheckAndApplyUpdatesAsync: update failed. ExtensionId={update.ExtensionId}", ex);
                results[update.ExtensionId] = false;
            }
        }

        return results;
    }

    #endregion

    #region Compatibility

    /// <inheritdoc/>
    public bool IsExtensionCompatible(ExtensionMetadata extension)
    {
        return _compatibilityChecker.IsCompatible(extension, _hostVersion);
    }

    #endregion

    #region Auto-update settings & scheduler

    /// <inheritdoc/>
    public void SetAutoUpdate(string extensionId, bool autoUpdate)
    {
        _autoUpdateSettings[extensionId] = autoUpdate;

        if (_options.PersistAutoUpdateSettings)
        {
            var installed = ExtensionCatalog.GetInstalledExtensionById(extensionId);
            if (installed != null)
            {
                installed.AutoUpdate = autoUpdate;
                ExtensionCatalog.AddOrUpdateInstalledExtension(installed);
            }
        }

        GeneralTracer.Info($"GeneralExtensionHost.SetAutoUpdate: ExtensionId={extensionId}, AutoUpdate={autoUpdate}");
    }

    /// <inheritdoc/>
    public void SetGlobalAutoUpdate(bool enabled)
    {
        _globalAutoUpdate = enabled;
        PersistSettings();
        GeneralTracer.Info($"GeneralExtensionHost.SetGlobalAutoUpdate: Enabled={enabled}");
    }

    /// <inheritdoc/>
    public bool IsAutoUpdateEnabled(string extensionId)
    {
        if (_autoUpdateSettings.TryGetValue(extensionId, out var setting))
        {
            return setting;
        }

        var installed = ExtensionCatalog.GetInstalledExtensionById(extensionId);
        if (installed != null && installed.AutoUpdate.HasValue)
        {
            return installed.AutoUpdate.Value;
        }

        return _globalAutoUpdate;
    }

    /// <inheritdoc/>
    public bool IsGlobalAutoUpdateEnabled()
    {
        return _globalAutoUpdate;
    }

    /// <inheritdoc/>
    public void StartAutoUpdate()
    {
        lock (_schedulerLock)
        {
            if (_autoUpdateTimer != null || _disposed)
            {
                return;
            }

            var interval = _options.AutoUpdateCheckInterval;
            if (interval <= TimeSpan.Zero)
            {
                interval = TimeSpan.FromHours(1);
            }

            _autoUpdateTimer = new Timer(OnAutoUpdateTick, null, interval, interval);
        }

        GeneralTracer.Info($"GeneralExtensionHost.StartAutoUpdate: scheduler started. Interval={_options.AutoUpdateCheckInterval}");
    }

    /// <inheritdoc/>
    public void StopAutoUpdate()
    {
        Timer? timer;
        lock (_schedulerLock)
        {
            timer = _autoUpdateTimer;
            _autoUpdateTimer = null;
        }

        timer?.Dispose();
        if (timer != null)
        {
            GeneralTracer.Info("GeneralExtensionHost.StopAutoUpdate: scheduler stopped.");
        }
    }

    private void OnAutoUpdateTick(object? state)
    {
        _ = RunAutoUpdateCycleAsync(_schedulerCts.Token);
    }

    private async Task RunAutoUpdateCycleAsync(CancellationToken cancellationToken)
    {
        // Skip if the previous cycle is still running — never overlap update cycles.
        if (!await _autoUpdateCycleGate.WaitAsync(0, cancellationToken))
        {
            GeneralTracer.Debug("GeneralExtensionHost.RunAutoUpdateCycleAsync: previous cycle still running; skipping tick.");
            return;
        }

        try
        {
            if (!_globalAutoUpdate)
            {
                GeneralTracer.Debug("GeneralExtensionHost.RunAutoUpdateCycleAsync: global auto-update disabled; skipping tick.");
                return;
            }

            await CheckAndApplyUpdatesAsync(respectAutoUpdateFlags: true, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Scheduler stopped — expected during shutdown.
        }
        catch (Exception ex)
        {
            GeneralTracer.Error("GeneralExtensionHost.RunAutoUpdateCycleAsync: auto-update cycle failed.", ex);
        }
        finally
        {
            _autoUpdateCycleGate.Release();
        }
    }

    private void LoadPersistedSettings()
    {
        if (!_options.PersistAutoUpdateSettings) return;

        try
        {
            if (!File.Exists(_hostSettingsPath)) return;
            var json = File.ReadAllText(_hostSettingsPath);
            var settings = JsonConvert.DeserializeObject<HostSettings>(json);
            if (settings != null)
            {
                _globalAutoUpdate = settings.GlobalAutoUpdate;
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralExtensionHost: could not load persisted settings. {ex.Message}");
        }
    }

    private void PersistSettings()
    {
        if (!_options.PersistAutoUpdateSettings) return;

        try
        {
            Directory.CreateDirectory(_extensionsDirectory);
            var json = JsonConvert.SerializeObject(new HostSettings { GlobalAutoUpdate = _globalAutoUpdate }, Formatting.Indented);
            var tempPath = _hostSettingsPath + ".tmp";

            File.WriteAllText(tempPath, json);
            if (File.Exists(_hostSettingsPath))
            {
                File.Delete(_hostSettingsPath);
            }
            File.Move(tempPath, _hostSettingsPath);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralExtensionHost: could not persist settings. {ex.Message}");
        }
    }

    private sealed class HostSettings
    {
        public bool GlobalAutoUpdate { get; set; }
    }

    #endregion

    #region Uninstall / Activate / Deactivate

    /// <inheritdoc/>
    public async Task<bool> UninstallExtensionAsync(
        string extensionId,
        CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"Uninstalling extension: {extensionId}");
        var extension = ExtensionCatalog.GetInstalledExtensionById(extensionId);
        if (extension == null)
        {
            GeneralTracer.Warn($"Extension not found for uninstall: {extensionId}");
            return false;
        }

        if (_lifecycleHooks != null)
        {
            var canProceed = await _lifecycleHooks.OnBeforeUninstallAsync(extension, cancellationToken);
            if (!canProceed)
            {
                GeneralTracer.Info($"Uninstall cancelled by lifecycle hook for: {extensionId}");
                return false;
            }
        }

        // Unload a running extension before removing it from disk.
        await UnloadIfLoadedAsync(extensionId, cancellationToken);

        ExtensionCatalog.RemoveInstalledExtension(extensionId);

        if (_lifecycleHooks != null)
            await _lifecycleHooks.OnAfterUninstallAsync(extensionId, cancellationToken);

        ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
        {
            ExtensionId = extensionId,
            ExtensionName = extension.Name,
            Status = ExtensionUpdateStatus.UpdateSuccessful,
            Phase = ExtensionUpdatePhase.Uninstall
        });

        GeneralTracer.Info($"Extension uninstalled: {extensionId}");
        return true;
    }

    /// <inheritdoc/>
    public async Task ActivateExtensionAsync(
        string extensionId,
        CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"Activating extension: {extensionId}");

        if (_lifecycleHooks != null)
            await _lifecycleHooks.OnBeforeActivateAsync(extensionId, cancellationToken);

        var extension = ExtensionCatalog.GetInstalledExtensionById(extensionId)
            ?? throw new InvalidOperationException($"Extension '{extensionId}' is not installed.");

        var directory = ResolveInstallDirectory(
            !string.IsNullOrWhiteSpace(extension.Name) ? extension.Name! : extensionId,
            extension.Version);

        if (!Directory.Exists(directory))
        {
            throw new InvalidOperationException($"Extension directory not found for '{extensionId}': {directory}");
        }

        var loaded = await _loader.LoadAsync(extension, directory, cancellationToken);

        if (loaded.EntryPoint != null)
        {
            await loaded.EntryPoint.OnActivateAsync();
        }

        GeneralTracer.Info($"Activation completed for extension: {extensionId}");

        ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
        {
            ExtensionId = extensionId,
            ExtensionName = extension.Name,
            Version = extension.Version,
            Status = ExtensionUpdateStatus.UpdateSuccessful,
            Phase = ExtensionUpdatePhase.Activation
        });

        if (_lifecycleHooks != null)
            await _lifecycleHooks.OnAfterActivateAsync(extensionId, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task DeactivateExtensionAsync(
        string extensionId,
        CancellationToken cancellationToken = default)
    {
        GeneralTracer.Info($"Deactivating extension: {extensionId}");

        if (_lifecycleHooks != null)
            await _lifecycleHooks.OnBeforeDeactivateAsync(extensionId, cancellationToken);

        var loaded = _loader.GetLoaded(extensionId);
        if (loaded != null)
        {
            if (loaded.EntryPoint != null)
            {
                await loaded.EntryPoint.OnDeactivateAsync();
            }

            await _loader.UnloadAsync(extensionId, cancellationToken);
        }
        else
        {
            GeneralTracer.Warn($"Deactivate requested for an extension that is not loaded: {extensionId}");
        }

        GeneralTracer.Info($"Deactivation completed for extension: {extensionId}");

        ExtensionUpdateStatusChanged?.Invoke(this, new ExtensionUpdateEventArgs
        {
            ExtensionId = extensionId,
            ExtensionName = loaded?.ExtensionId,
            Status = ExtensionUpdateStatus.UpdateSuccessful,
            Phase = ExtensionUpdatePhase.Activation
        });

        if (_lifecycleHooks != null)
            await _lifecycleHooks.OnAfterDeactivateAsync(extensionId, cancellationToken);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Unloads the extension when it is currently loaded (best effort — a failing unload must
    /// not block uninstall/rollback, the filesystem errors would surface with a clear message).
    /// </summary>
    private async Task UnloadIfLoadedAsync(string extensionId, CancellationToken cancellationToken)
    {
        var loaded = _loader.GetLoaded(extensionId);
        if (loaded == null) return;

        try
        {
            if (loaded.EntryPoint != null)
            {
                await loaded.EntryPoint.OnDeactivateAsync();
            }

            await _loader.UnloadAsync(extensionId, cancellationToken);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"GeneralExtensionHost: failed to unload extension '{extensionId}' before removal. {ex.Message}");
        }
    }

    /// <summary>
    /// Recursively copy a directory and all its contents
    /// </summary>
    /// <param name="sourceDir">Source directory path</param>
    /// <param name="targetDir">Target directory path</param>
    private void CopyDirectory(string sourceDir, string targetDir)
    {
        // Create target directory
        Directory.CreateDirectory(targetDir);

        // Copy all files
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            var targetFile = Path.Combine(targetDir, fileName);
            File.Copy(file, targetFile, true);
        }

        // Recursively copy subdirectories
        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            var dirName = Path.GetFileName(subDir);
            var targetSubDir = Path.Combine(targetDir, dirName);
            CopyDirectory(subDir, targetSubDir);
        }
    }

    /// <summary>
    /// Sanitize a string to be safe for use as a directory name.
    /// Mirrors ExtensionCatalog.SanitizeDirectoryName.
    /// </summary>
    internal static string SanitizeName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "unknown";
        }

        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = string.Join("_", name.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));

        // Defense in depth: relative-path components must never survive sanitization.
        if (sanitized == "." || sanitized == "..")
        {
            return "unknown";
        }

        return string.IsNullOrEmpty(sanitized) ? "unknown" : sanitized;
    }

    /// <summary>
    /// Sanitizes a server-provided file extension (e.g. ".zip"). Empty/missing values default
    /// to ".zip"; anything outside the [dot + alphanumerics + underscore/hyphen, max 10 chars]
    /// whitelist is reduced to ".zip".
    /// </summary>
    internal static string SanitizeFileExtension(string? format)
    {
        if (string.IsNullOrWhiteSpace(format))
        {
            return ".zip";
        }

        var trimmed = format!.Trim().TrimEnd('.');

        // Whitelist: must start with a dot and contain only alphanumerics, underscores and hyphens.
        if (trimmed.Length < 2 || trimmed.Length > 11 || trimmed[0] != '.')
        {
            return ".zip";
        }

        for (var i = 1; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            var ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
            if (!ok)
            {
                return ".zip";
            }
        }

        return trimmed;
    }

    /// <summary>
    /// Securely extract a ZIP archive with path traversal (Zip Slip) protection and
    /// zip-bomb limits (entry count + total uncompressed size). A violating archive aborts
    /// the whole extraction so partial malicious installs can never succeed.
    /// </summary>
    /// <param name="zipPath">Path to the ZIP archive.</param>
    /// <param name="destinationDir">Target extraction directory.</param>
    /// <param name="maxEntries">Maximum number of archive entries allowed.</param>
    /// <param name="maxUncompressedBytes">Maximum total uncompressed size allowed.</param>
    private static async Task SafeExtractZipAsync(string zipPath, string destinationDir, int maxEntries, long maxUncompressedBytes)
    {
        var fullDestDir = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        await Task.Run(() =>
        {
            using var archive = ZipFile.OpenRead(zipPath);

            if (archive.Entries.Count > maxEntries)
            {
                throw new InvalidOperationException(
                    $"Archive rejected: {archive.Entries.Count} entries exceed the configured limit of {maxEntries}.");
            }

            long totalUncompressed = 0;

            foreach (var entry in archive.Entries)
            {
                totalUncompressed += entry.Length;
                if (totalUncompressed > maxUncompressedBytes)
                {
                    throw new InvalidOperationException(
                        $"Archive rejected: uncompressed size {totalUncompressed} bytes exceeds the configured limit of {maxUncompressedBytes} bytes.");
                }

                // Decode entry name; ZipArchive entries can use backslashes on some platforms
                var entryName = entry.FullName.Replace('\\', '/');

                // Combine and normalize to detect traversal
                var destinationPath = Path.GetFullPath(Path.Combine(fullDestDir, entryName));

                // Validate that the resolved path stays within the destination directory
                if (!destinationPath.StartsWith(fullDestDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && destinationPath != fullDestDir)
                {
                    // Fail the whole install instead of partially installing a tampered package.
                    GeneralTracer.Error($"SafeExtractZipAsync: path traversal detected for entry '{entry.FullName}' -> '{destinationPath}'. Aborting extraction.");
                    throw new InvalidOperationException(
                        $"Archive rejected: entry '{entry.FullName}' escapes the target directory (Zip Slip).");
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    // Directory entry
                    Directory.CreateDirectory(destinationPath);
                }
                else
                {
                    // Ensure parent directory exists
                    var parentDir = Path.GetDirectoryName(destinationPath);
                    if (parentDir != null)
                    {
                        Directory.CreateDirectory(parentDir);
                    }

                    entry.ExtractToFile(destinationPath, overwrite: true);
                }
            }
        });
    }

    /// <summary>
    /// Compute the SHA256 hash of a file.
    /// </summary>
    /// <param name="filePath">Path to the file.</param>
    /// <returns>Hexadecimal SHA256 hash string.</returns>
    private static Task<string> ComputeFileSha256Async(string filePath)
    {
        return Task.Run(() =>
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            var hashBytes = sha256.ComputeHash(stream);
            return BitConverter.ToString(hashBytes).Replace("-", "").ToLowerInvariant();
        });
    }

    /// <summary>
    /// Safely delete a file, ignoring errors if the file does not exist.
    /// </summary>
    private static void SafeDeleteFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"SafeDeleteFile: failed to delete {filePath}. {ex.Message}");
        }
    }

    private static ExtensionMetadata ToMetadata(ExtensionDTO dto)
    {
        return new ExtensionMetadata
        {
            Id = dto.Id,
            Name = dto.Name,
            DisplayName = dto.DisplayName,
            Version = dto.Version,
            FileSize = dto.FileSize,
            UploadTime = dto.UploadTime,
            Status = dto.Status,
            Description = dto.Description,
            Format = dto.Format,
            Hash = dto.Hash,
            Signature = dto.Signature,
            Publisher = dto.Publisher,
            License = dto.License,
            Categories = dto.Categories != null ? string.Join(",", dto.Categories) : null,
            SupportedPlatforms = dto.SupportedPlatforms,
            MinHostVersion = dto.MinHostVersion,
            MaxHostVersion = dto.MaxHostVersion,
            ReleaseDate = dto.ReleaseDate,
            Dependencies = dto.Dependencies != null ? string.Join(",", dto.Dependencies) : null,
            IsPreRelease = dto.IsPreRelease,
            DownloadUrl = dto.DownloadUrl,
            CustomProperties = dto.CustomProperties != null ?
                JsonConvert.SerializeObject(dto.CustomProperties) : null
        };
    }

    #endregion

    /// <summary>
    /// Stops the auto-update scheduler and releases host-owned resources.
    /// Injected dependencies are NOT disposed (their owner — usually the DI container — manages them).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        StopAutoUpdate();
        _schedulerCts.Cancel();
        _autoUpdateCycleGate.Dispose();
        _schedulerCts.Dispose();

        _downloadQueue.DownloadStatusChanged -= OnDownloadStatusChanged;

        if (_ownsDownloadQueue)
        {
            _downloadQueue.Dispose();
        }
    }
}
