using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Download.Abstractions;
using GeneralUpdate.Core.Network;
using GeneralUpdate.Core.Download.Models;

namespace GeneralUpdate.Core.Download.Executors;

/// <summary>
/// HTTP-based file download executor supporting resumable downloads via the Range request header
/// and chunked streaming downloads.
/// </summary>
/// <remarks>
/// <para>
/// This class implements <see cref="IDownloadExecutor"/> and provides the core functionality
/// for downloading files from HTTP endpoints.
/// </para>
/// <para>
/// Key features:
/// <list type="bullet">
///   <item><term>Resumable downloads</term><description>Uses the HTTP Range header to continue
///         downloads from where they were interrupted. Can be enabled or disabled via the
///         <c>enableResume</c> parameter. Automatically falls back to a full download when the
///         server does not support partial content responses.</description></item>
///   <item><term>Chunked streaming download</term><description>Reads and writes data streams in
///         8 KB chunks, avoiding loading the entire file into memory.</description></item>
///   <item><term>Progress reporting</term><description>Reports download progress via
///         <c>IProgress&lt;DownloadProgress&gt;</c> every 250 milliseconds, including bytes
///         downloaded, total bytes, and percentage.</description></item>
///   <item><term>Timeout control</term><description>Supports configurable per-request timeouts
///         via the <c>timeout</c> parameter.</description></item>
///   <item><term>Authentication support</term><description>Reads authentication scheme and token
///         from <c>DownloadAsset</c> to provide HTTP Bearer or custom authentication for
///         authorized download sources.</description></item>
///   <item><term>Cancellation support</term><description>Supports cancelling in-progress downloads
///         via <c>CancellationToken</c>.</description></item>
/// </list>
/// </para>
/// <para>
/// This executor is used by higher-level components such as <c>DefaultDownloadOrchestrator</c>
/// and <c>OssStrategy</c> as the actual HTTP download engine.
/// </para>
/// </remarks>
public class HttpDownloadExecutor : IDownloadExecutor
{
    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;
    private readonly bool _enableResume;

    /// <summary>
    /// Initializes a new instance of the <see cref="HttpDownloadExecutor"/> class
    /// with the specified HTTP client, timeout, and resume options.
    /// </summary>
    /// <param name="client">The <see cref="HttpClient"/> instance used to send HTTP requests. Must not be null.</param>
    /// <param name="timeout">The timeout duration for each HTTP request. Defaults to 30 seconds.</param>
    /// <param name="enableResume">Whether to enable resumable download support. Defaults to true.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="client"/> is null.</exception>
    public HttpDownloadExecutor(HttpClient client, TimeSpan? timeout = null, bool enableResume = true)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _timeout = timeout ?? TimeSpan.FromSeconds(30);
        _enableResume = enableResume;
    }

    /// <summary>
    /// Asynchronously executes the download of a single asset file.
    /// </summary>
    /// <param name="asset">The asset information to download, including URL, file name, size, and hash.</param>
    /// <param name="destPath">The destination local file path for the download.</param>
    /// <param name="progress">An optional progress reporter for reporting download progress.</param>
    /// <param name="token">An optional cancellation token to cancel the download operation.</param>
    /// <returns>A <see cref="DownloadResult"/> containing the download outcome (success/failure, bytes downloaded, duration, etc.).</returns>
    /// <remarks>
    /// <para>
    /// Download flow:
    /// </para>
    /// <list type="number">
    ///   <item>Checks whether a partially downloaded file already exists at the destination (for resume support).</item>
    ///   <item>Creates an HTTP GET request, adding a Range header if resume is enabled and a partial file exists.</item>
    ///   <item>If the asset provides an authentication scheme and token, adds an Authorization header.</item>
    ///   <item>Sends the request and reads the response stream.</item>
    ///   <item>If the server returns a non-206 PartialContent status code, starts the download from the beginning.</item>
    ///   <item>Reads and writes the file in chunks using <see cref="StreamDownloadAsync"/> with an 8 KB buffer.</item>
    ///   <item>Reports 100% progress after the download completes.</item>
    /// </list>
    /// <para>
    /// If an exception occurs during download (excluding <c>OperationCanceledException</c>),
    /// a <c>DownloadResult</c> containing the error information is returned instead of throwing.
    /// </para>
    /// </remarks>
    public async Task<DownloadResult> ExecuteAsync(
        DownloadAsset asset, string destPath,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        int retries = 0;
        long existingBytes = 0;

        // Check for existing partial file (resume support; skip when disabled)
        if (_enableResume && File.Exists(destPath))
        {
            existingBytes = new FileInfo(destPath).Length;
        }

        try
        {
            GeneralTracer.Debug($"HttpDownloadExecutor: start '{asset.Url}' -> '{destPath}' (resume from {existingBytes} bytes, timeout {_timeout.TotalSeconds:0}s).");
            using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
            if (_enableResume && existingBytes > 0)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existingBytes, null);

            // Apply per-asset auth if provided by server (e.g. GeneralSpacestation signed URLs or Bearer tokens)
            if (!string.IsNullOrEmpty(asset.AuthScheme) && !string.IsNullOrEmpty(asset.AuthToken))
            {
                request.Headers.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue(asset.AuthScheme, asset.AuthToken);
            }

            // Apply global auth provider and extra headers (e.g. X-Tenant-Id) from HttpClientProvider.
            // This ensures download requests carry the same auth context as version validation
            // and status reporting requests.
            await HttpClientProvider.ApplyAuthAsync(request, token).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(_timeout);

            using var response = await _client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            // A 416 means the Range start is beyond the entity. With resume enabled the
            // common case is a fully-downloaded leftover from a previous run: the entity
            // length advertised by Content-Range equals the local length, so the file is
            // already complete — accept it and let the (mandatory) hash check decide.
            // A length mismatch means the local prefix is stale/oversized; drop it and
            // surface a retryable error so the next attempt fetches the file from scratch.
            if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                var entityLength = response.Content.Headers.ContentRange?.Length;
                if (existingBytes > 0 && entityLength.HasValue && entityLength.Value == existingBytes)
                {
                    GeneralTracer.Info($"HttpDownloadExecutor: 416 with matching length {existingBytes} for '{destPath}', treating the resumed file as complete.");
                    sw.Stop();
                    progress?.Report(new DownloadProgress(
                        Path.GetFileName(destPath), existingBytes, existingBytes,
                        100, DownloadStatus.Completed, asset.VersionContext));
                    return new DownloadResult(asset, destPath, existingBytes, sw.Elapsed, retries, true, null);
                }

                GeneralTracer.Warn($"HttpDownloadExecutor: 416 for '{destPath}' (local={existingBytes}, entity={entityLength?.ToString() ?? "unknown"}), discarding the local prefix for a full re-download.");
                if (existingBytes > 0 && File.Exists(destPath))
                {
                    File.SetAttributes(destPath, FileAttributes.Normal);
                    File.Delete(destPath);
                }
                throw new HttpRequestException($"Server responded 416 RequestedRangeNotSatisfiable for '{asset.Url}'.");
            }

            // Validate status BEFORE touching the local partial. Deleting the resume
            // prefix on a 5xx/4xx response would throw away perfectly good progress.
            response.EnsureSuccessStatusCode();

            if (_enableResume && existingBytes > 0 && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            {
                GeneralTracer.Debug($"HttpDownloadExecutor: server returned {response.StatusCode} (expected 206) for '{destPath}', restarting the download from scratch.");
                existingBytes = 0;
                if (File.Exists(destPath)) File.Delete(destPath);
            }

            var totalBytes = response.Content.Headers.ContentLength ?? -1;

            // A zero/unknown-length payload for an asset the plan declares non-empty is a
            // broken source, not a completed transfer: the length check below compares
            // against totalBytes, so 0 (or absent) would accept a wholly empty response as
            // success. A Linux managed-HttpListener "abort", for one, completes a
            // never-started response with default empty headers instead of truly dropping
            // the connection — without this guard that quirk records a dropped transfer
            // as a successful 0-byte download.
            if (totalBytes <= 0 && asset.Size > 0 && existingBytes == 0)
                throw new HttpRequestException(
                    $"Server returned an empty body for '{asset.Name}' (expected {asset.Size} bytes).");

            var mode = existingBytes > 0 ? FileMode.Append : FileMode.Create;
            var directory = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            using var fs = new FileStream(destPath, mode, FileAccess.Write, FileShare.None);
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);

            // The body read is covered by an inactivity watchdog (reset on every chunk),
            // so a half-open connection that stops sending bytes aborts instead of hanging
            // forever. CancelAfter above only bounds the response-header wait.
            var (downloaded, elapsed) = await StreamDownloadAsync(stream, fs, totalBytes, existingBytes,
                destPath, progress, sw, cts.Token, asset.VersionContext, _timeout).ConfigureAwait(false);

            // Verify the transfer length whenever the server announced one (simple 200/206).
            if (totalBytes > 0)
            {
                var expectedLength = totalBytes + existingBytes;
                if (downloaded != expectedLength)
                    throw new IOException($"Truncated download for '{asset.Name}': expected {expectedLength} bytes but received {downloaded}.");
            }

            progress?.Report(new DownloadProgress(
                Path.GetFileName(destPath), downloaded,
                totalBytes > 0 ? totalBytes + existingBytes : null,
                100, DownloadStatus.Completed, asset.VersionContext));

            return new DownloadResult(asset, destPath, downloaded, elapsed, retries, true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // A cancellation coming from the internal timeout (not the caller's token)
            // is a timeout, not a user cancellation — surface it as such for the retry
            // policy and telemetry.
            var effective = ex is TaskCanceledException && !token.IsCancellationRequested
                ? new TimeoutException($"Download of '{asset.Name}' timed out after {_timeout.TotalSeconds:0}s without data.", ex)
                : ex;
            GeneralTracer.Error($"HttpDownloadExecutor: download failed '{asset.Url}' -> '{destPath}' after {sw.Elapsed}. {effective.Message}", effective);
            sw.Stop();
            return new DownloadResult(asset, destPath, existingBytes, sw.Elapsed, retries, false, effective.Message)
            {
                Error = effective,
                FailureCategory = effective is TimeoutException
                    ? Reporting.FailureCategory.Timeout
                    : Reporting.FailureCategory.Download
            };
        }
    }

    /// <summary>
    /// Shared download loop: reads data from a source stream, writes to a destination stream,
    /// and reports download progress. This method is reused by both the HTTP and Oss executors
    /// to avoid duplicating the buffering/reading/writing/progress-reporting logic.
    /// </summary>
    /// <param name="source">The source data stream (typically from an HTTP response stream).</param>
    /// <param name="dest">The destination file stream.</param>
    /// <param name="totalBytes">The total content size reported by the server (may be -1 if unknown).</param>
    /// <param name="existingBytes">The number of already-downloaded bytes (for resume support).</param>
    /// <param name="destPath">The destination file path (used only for file name display in progress reports).</param>
    /// <param name="progress">An optional progress reporter.</param>
    /// <param name="sw">A stopwatch for measuring download duration.</param>
    /// <param name="token">A cancellation token.</param>
    /// <param name="inactivityTimeout">
    /// Optional per-read inactivity timeout. The timer is reset every time data arrives,
    /// so it bounds gaps between chunks rather than the whole transfer; an active
    /// download of any size is never cut short. A stalled connection cancels the read.
    /// </param>
    /// <returns>A tuple containing the actual bytes downloaded and the elapsed duration.</returns>
    /// <remarks>
    /// <para>
    /// The download loop uses an 8192-byte (8 KB) buffer for chunked reading to avoid
    /// excessive memory consumption.
    /// </para>
    /// <para>
    /// Progress is reported every 250 milliseconds, or immediately upon download completion.
    /// Progress information includes the file name, bytes downloaded, total bytes (if known),
    /// and completion percentage.
    /// </para>
    /// </remarks>
    internal static async Task<(long Downloaded, TimeSpan Elapsed)> StreamDownloadAsync(
        Stream source, Stream dest, long totalBytes, long existingBytes,
        string destPath, IProgress<DownloadProgress>? progress, Stopwatch sw, CancellationToken token,
        object? versionContext = null, TimeSpan? inactivityTimeout = null)
    {
        var buffer = new byte[8192];
        long downloaded = existingBytes;
        long lastReport = 0;
        int read;

        CancellationTokenSource? stallCts = null;
        Task? watchdog = null;
        // Environment.TickCount is available on every target (incl. netstandard2.0);
        // int subtraction stays correct across the ~49-day wrap.
        int lastActivityMs = Environment.TickCount;
        if (inactivityTimeout is { TotalMilliseconds: > 0 } timeout)
        {
            stallCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var periodMs = (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
            watchdog = Task.Run(async () =>
            {
                try
                {
                    while (!stallCts.IsCancellationRequested)
                    {
                        await Task.Delay(periodMs, stallCts.Token).ConfigureAwait(false);
                        var idleMs = Environment.TickCount - Volatile.Read(ref lastActivityMs);
                        if (idleMs >= periodMs)
                        {
                            stallCts.Cancel();
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Normal shutdown.
                }
            });
        }

        var readToken = stallCts?.Token ?? token;
        try
        {
            while ((read = await source.ReadAsync(buffer, 0, buffer.Length, readToken).ConfigureAwait(false)) > 0)
            {
                Volatile.Write(ref lastActivityMs, Environment.TickCount);
                await dest.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                downloaded += read;

                var now = sw.ElapsedMilliseconds;
                if (now - lastReport >= 250 || downloaded == totalBytes + existingBytes)
                {
                    lastReport = now;
                    var pct = totalBytes > 0 ? (double)downloaded / (totalBytes + existingBytes) * 100 : -1;
                    progress?.Report(new DownloadProgress(
                        Path.GetFileName(destPath), downloaded,
                        totalBytes > 0 ? totalBytes + existingBytes : null,
                        pct, DownloadStatus.Downloading, versionContext));
                }
            }
        }
        finally
        {
            if (stallCts != null)
            {
                stallCts.Cancel();
                stallCts.Dispose();
                if (watchdog != null)
                {
                    try { await watchdog.ConfigureAwait(false); }
                    catch { /* watchdog never throws beyond cancellation */ }
                }
            }
        }

        sw.Stop();
        return (downloaded, sw.Elapsed);
    }
}
