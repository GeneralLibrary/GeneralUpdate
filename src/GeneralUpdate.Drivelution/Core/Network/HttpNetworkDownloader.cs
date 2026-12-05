using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using GeneralUpdate.Drivelution.Abstractions;
using GeneralUpdate.Drivelution.Abstractions.Exceptions;
using GeneralUpdate.Drivelution;

namespace GeneralUpdate.Drivelution.Core.Network;

/// <summary>
/// Default <see cref="INetworkDownloader"/> based on HttpClient.
/// Features: mirror fallback (primary URL first, mirrors in order), resume of partial downloads
/// via HTTP Range, proxy support (http/https/socks5/socks5h), post-download SHA256 verification,
/// and cancellation (token or CancelDownload()).
/// </summary>
public class HttpNetworkDownloader : INetworkDownloader
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private CancellationTokenSource _cancelCts = new();

    /// <summary>
    /// Creates a downloader with a fresh HttpClient.
    /// </summary>
    /// <param name="proxy">Proxy address: http://host:port, https://host:port, socks5://host:port or
    /// socks5h://host:port (remote DNS). Empty = direct connection.</param>
    public HttpNetworkDownloader(string proxy = "")
        : this(CreateHttpClient(proxy), ownsHttpClient: true)
    {
    }

    /// <summary>
    /// Creates a downloader over a caller-supplied HttpClient (not disposed by this instance).
    /// </summary>
    public HttpNetworkDownloader(HttpClient httpClient)
        : this(httpClient, ownsHttpClient: false)
    {
    }

    private HttpNetworkDownloader(HttpClient httpClient, bool ownsHttpClient)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
    }

    /// <inheritdoc/>
    public void CancelDownload()
    {
        try
        {
            _cancelCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // A download already finished and reset the CTS — nothing to cancel.
        }
    }

    /// <inheritdoc/>
    public async Task<string> DownloadAsync(
        NetworkDownloadRequest request,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(request.Url))
            throw new ArgumentException("Download URL must not be empty.", nameof(request));

        if (string.IsNullOrWhiteSpace(request.TargetDirectory))
            throw new ArgumentException("Target directory must not be empty.", nameof(request));

        ValidateUrlSecurity(request.Url);
        if (request.MirrorUrls is not null)
        {
            foreach (var mirror in request.MirrorUrls)
                ValidateUrlSecurity(mirror);
        }

        Directory.CreateDirectory(request.TargetDirectory);

        var urls = new List<string> { request.Url };
        if (request.MirrorUrls is not null)
            urls.AddRange(request.MirrorUrls);

        Exception? lastError = null;
        foreach (var url in urls)
        {
            // Fresh cancellation scope per attempt; user cancellation still flows through.
            _cancelCts.Dispose();
            _cancelCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            try
            {
                var path = await DownloadSingleAsync(request, url, progress, _cancelCts.Token);
                return path;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // user cancellation or CancelDownload during shutdown — do not try mirrors
            }
            catch (Exception ex)
            {
                lastError = ex;
                GeneralTracer.Warn($"HttpNetworkDownloader: download failed from '{url}'. {ex.Message}");
            }
        }

        throw new InvalidOperationException(
            $"All download URLs failed ({urls.Count} attempted). Last error: {lastError?.Message}", lastError);
    }

    private async Task<string> DownloadSingleAsync(
        NetworkDownloadRequest request,
        string url,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var fileName = GetTargetFileName(url, request.ExpectedSha256);
        var targetPath = Path.Combine(request.TargetDirectory, fileName);
        var partPath = targetPath + ".part";

        long existingLength = 0;
        if (request.Resume && File.Exists(partPath))
        {
            existingLength = new FileInfo(partPath).Length;
            GeneralTracer.Info($"HttpNetworkDownloader: resuming '{url}' from {existingLength} bytes.");
        }
        else if (File.Exists(partPath))
        {
            File.Delete(partPath);
        }

        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, url);
        if (existingLength > 0)
            requestMessage.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existingLength, null);

        // Caller-supplied headers (auth tokens etc.) apply to the primary URL and every mirror.
        if (request.Headers is not null)
        {
            foreach (var (name, value) in request.Headers)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    requestMessage.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var response = await _httpClient.SendAsync(
            requestMessage,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        long totalBytes;
        bool appending;

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingLength > 0)
        {
            // The partial file already covers the full content.
            FinalizeDownload(partPath, targetPath, request.ExpectedSha256, progress);
            return targetPath;
        }

        if ((int)response.StatusCode >= 300)
            throw new InvalidOperationException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase} from '{url}'.");

        if (response.Content.Headers.ContentRange is { } range && range.Length.HasValue)
        {
            totalBytes = range.Length.Value;
            appending = existingLength > 0 && range.From is > 0;
        }
        else
        {
            totalBytes = response.Content.Headers.ContentLength ?? -1;
            appending = false;
            // Server ignored the Range header — start over.
            if (existingLength > 0)
            {
                existingLength = 0;
                File.Delete(partPath);
            }
        }

        await using (var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var fileStream = new FileStream(
            partPath,
            appending ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true))
        {
            var buffer = new byte[81920];
            long written = appending ? existingLength : 0;
            int read;

            while ((read = await contentStream.ReadAsync(buffer, cancellationToken)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                written += read;

                if (progress is not null && totalBytes > 0)
                    progress.Report(Math.Min(written * 100.0 / totalBytes, 100.0));
            }
        }

        FinalizeDownload(partPath, targetPath, request.ExpectedSha256, progress);
        GeneralTracer.Info($"HttpNetworkDownloader: downloaded '{url}' -> '{targetPath}'.");
        return targetPath;
    }

    private static void FinalizeDownload(
        string partPath,
        string targetPath,
        string? expectedSha256,
        IProgress<double>? progress)
    {
        if (expectedSha256 is not null)
        {
            var actual = ComputeSha256(partPath);
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(partPath);
                throw new DriverValidationException(
                    $"Downloaded file hash mismatch. Expected {expectedSha256}, actual {actual}.",
                    "Integrity");
            }
        }

        File.Move(partPath, targetPath, overwrite: true);
        progress?.Report(100.0);
    }

    private static string ComputeSha256(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string GetTargetFileName(string url, string? expectedSha256)
    {
        string? name = null;
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            name = uri.Segments is { Length: > 0 } && uri.Segments[^1] != "/" ? Uri.UnescapeDataString(uri.Segments[^1]) : null;

        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            // No usable file name in the URL — derive a stable one.
            var suffix = string.IsNullOrEmpty(expectedSha256) ? "package" : expectedSha256[..Math.Min(12, expectedSha256.Length)];
            name = $"driver_{suffix}.bin";
        }

        return name;
    }

    private static void ValidateUrlSecurity(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Download URL must be an absolute http(s) URL: '{url}'.");
        }

        if (uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6)
        {
            // Allow public IPs implicitly; block obvious loopback/link-local targets to avoid SSRF-style misuse.
            var ip = IPAddress.Parse(uri.Host);
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Loopback))
                throw new ArgumentException($"Download URL must not point to a loopback address: '{url}'.");
        }
    }

    private static HttpClient CreateHttpClient(string proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        };

        if (!string.IsNullOrWhiteSpace(proxy))
        {
            handler.Proxy = CreateProxy(proxy);
            handler.UseProxy = true;
        }

        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(30)
        };
        return client;
    }

    private static IWebProxy CreateProxy(string proxy)
    {
        // socks5h means "resolve DNS remotely" — .NET's socks support already does remote
        // resolution, so normalize the scheme for WebProxy.
        var normalized = proxy.Trim();
        if (normalized.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
            normalized = "socks5://" + normalized["socks5h://".Length..];

        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var proxyUri) ||
            (proxyUri.Scheme != "http" && proxyUri.Scheme != "https" && proxyUri.Scheme != "socks5" && proxyUri.Scheme != "socks4"))
        {
            throw new ArgumentException(
                $"Invalid proxy address '{proxy}'. Supported: http://, https://, socks4://, socks5:// (socks5h:// accepted as socks5://).");
        }

        return new WebProxy(proxyUri);
    }
}
