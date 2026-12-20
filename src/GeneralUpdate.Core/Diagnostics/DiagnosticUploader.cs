using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.FileSystem;
using GeneralUpdate.Core.JsonContext;

namespace GeneralUpdate.Core.Diagnostics;

/// <summary>
/// End-to-end diagnostic uploader: builds schema 3 bundles on update failures, persists
/// them into the installation's diagnostics directory, and later uploads them — every
/// confirmed upload deletes its files ("upload-then-delete" contract). Disabled unless
/// the host explicitly configures the endpoint; failures never affect the update flow.
/// </summary>
public sealed class DiagnosticUploader : IDisposable
{
    private readonly string _directory;
    private readonly ArtifactUploadClient _client;
    private readonly HttpClient _httpClient;
    private readonly string _targetName;
    private readonly string _version;
    private readonly int _platform;
    private readonly TimeSpan _eventLogWindow;
    private int _flushing;

    internal DiagnosticUploader(string directory, ArtifactUploadClient client, HttpClient httpClient,
        string targetName, string version, int platform, TimeSpan eventLogWindow)
    {
        _directory = directory;
        _client = client;
        _httpClient = httpClient;
        _targetName = targetName;
        _version = version;
        _platform = platform;
        _eventLogWindow = eventLogWindow;
    }

    /// <summary>
    /// Creates an uploader when diagnostic upload is enabled with a valid endpoint.
    /// Server-identity headers/form fields ride along verbatim (host-side semantics).
    /// Returns null — never throws — when the endpoint is missing or invalid, so a
    /// half-configured host silently keeps the basic report-only behavior.
    /// </summary>
    public static DiagnosticUploader? TryCreate(Configuration.UpdateContext config,
        string stateRoot, int platform)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));
        if (!config.DiagnosticUploadEnabled || string.IsNullOrWhiteSpace(config.DiagnosticUploadUrl))
            return null;
        try
        {
            var endpoint = new Uri(config.DiagnosticUploadUrl);
            var httpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            try
            {
                var client = new ArtifactUploadClient(httpClient, endpoint,
                    config.DiagnosticUploadHeaders, config.DiagnosticUploadFormFields);
                var directory = FileSystem.UpdateStateDirectory.DiagnosticsDirectory(stateRoot);
                return new DiagnosticUploader(directory, client, httpClient,
                    config.MainAppName, config.LastVersion ?? config.ClientVersion, platform,
                    config.DiagnosticEventLogWindow);
            }
            catch
            {
                httpClient.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DiagnosticUploader: diagnostic upload stays disabled — {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Builds and persists a bundle for one update failure. Collection and packaging
    /// problems are logged and swallowed — the failure path must stay unaffected.
    /// </summary>
    public void Capture(DiagnosticFailureContext failure)
    {
        try
        {
            DiagnosticBundleBuilder.BuildBundle(_directory, _targetName, _version, _platform,
                failure, _eventLogWindow);
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DiagnosticUploader: failed to build the diagnostic bundle: {ex.Message}");
        }
    }

    /// <summary>
    /// Uploads every persisted bundle once, single-flight. Confirmed uploads delete their
    /// files; failures keep them for the next flush. Never throws.
    /// </summary>
    public async Task FlushAsync(CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref _flushing, 1, 0) == 1) return;
        try
        {
            foreach (var zipPath in Directory.GetFiles(_directory, "*.zip").OrderBy(File.GetLastWriteTimeUtc))
            {
                token.ThrowIfCancellationRequested();
                var metaPath = Path.ChangeExtension(zipPath, ".meta.json");
                if (!File.Exists(metaPath))
                {
                    // A partial bundle without metadata cannot be uploaded; remove it so
                    // the directory does not accumulate orphans.
                    TryDelete(zipPath);
                    continue;
                }

                ArtifactUploadMetadata? metadata;
                byte[] zipBytes;
                try
                {
                    metadata = JsonSerializer.Deserialize(File.ReadAllBytes(metaPath),
                        DiagnosticUploadMetadataJsonContext.Default.ArtifactUploadMetadata);
                    zipBytes = File.ReadAllBytes(zipPath);
                }
                catch (Exception ex)
                {
                    GeneralTracer.Warn($"DiagnosticUploader: unreadable bundle '{Path.GetFileName(zipPath)}' removed — {ex.Message}");
                    TryDelete(zipPath);
                    TryDelete(metaPath);
                    continue;
                }

                if (metadata == null || string.IsNullOrEmpty(metadata.Guid))
                {
                    TryDelete(zipPath);
                    TryDelete(metaPath);
                    continue;
                }

                try
                {
                    var result = await _client.UploadAsync(metadata, zipBytes, token).ConfigureAwait(false);
                    TryDelete(zipPath);
                    TryDelete(metaPath);
                    GeneralTracer.Info(
                        $"DiagnosticUploader: bundle {metadata.Guid} uploaded (duplicate={result.Duplicate}, parsed={result.Parsed}).");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    GeneralTracer.Warn($"DiagnosticUploader: bundle {metadata.Guid} upload deferred — {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DiagnosticUploader: flush failed — {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _flushing, 0);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            GeneralTracer.Warn($"DiagnosticUploader: failed to delete '{path}': {ex.Message}");
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
