using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Common.Models;
using Newtonsoft.Json;

namespace GeneralUpdate.Extension.Communication;

/// <summary>
/// HTTP client for extension API communication
/// </summary>
public class ExtensionHttpClient : IExtensionHttpClient, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _serverUrl;
    private readonly bool _ownsHttpClient;

    /// <summary>
    /// Controls whether <see cref="QueryExtensionsAsync"/> uses POST (default: false, backward-compatible).
    /// Set to true for servers that support [HttpPost]; false preserves the legacy [HttpGet] with [FromBody] behavior.
    /// </summary>
    public bool UsePostForQuery { get; set; } = false;

    /// <summary>
    /// When true (default) and the initial GET query fails (most proxies/gateways silently drop
    /// GET request bodies), the request is retried once with POST.
    /// </summary>
    public bool AutoFallbackToPost { get; set; } = true;

    /// <summary>
    /// Initialize extension HTTP client (convenience constructor — creates its own HttpClient).
    /// Prefer the <see cref="ExtensionHttpClient(string,string,string,HttpClient)"/> overload
    /// that accepts an externally managed <see cref="HttpClient"/> for better connection pooling.
    /// </summary>
    /// <param name="serverUrl">Server base URL</param>
    /// <param name="scheme">Authentication scheme (e.g., "Bearer")</param>
    /// <param name="token">Authentication token</param>
    /// <param name="timeout">Optional request timeout; null keeps the platform default.</param>
    /// <param name="proxy">Optional proxy URI string (e.g. "http://127.0.0.1:8080").</param>
    /// <param name="userAgent">Optional User-Agent header.</param>
    /// <param name="useSystemProxy">
    /// When false the client ignores the OS proxy and connects directly
    /// (HttpClientHandler.UseProxy = false). Default: true (platform behavior).
    /// </param>
    public ExtensionHttpClient(
        string serverUrl,
        string scheme,
        string token,
        TimeSpan? timeout = null,
        string? proxy = null,
        string? userAgent = null,
        bool useSystemProxy = true)
        : this(serverUrl, scheme, token, CreateConfiguredHttpClient(timeout, proxy, userAgent, useSystemProxy), ownsHttpClient: true)
    {
    }

    /// <summary>
    /// Initialize extension HTTP client with an externally managed <see cref="HttpClient"/>.
    /// Use this overload with <see cref="IHttpClientFactory"/> for optimal connection management.
    /// </summary>
    /// <param name="serverUrl">Server base URL</param>
    /// <param name="scheme">Authentication scheme (e.g., "Bearer")</param>
    /// <param name="token">Authentication token</param>
    /// <param name="httpClient">Externally managed HttpClient instance</param>
    /// <param name="ownsHttpClient">If true, the HttpClient will be disposed when this instance is disposed</param>
    public ExtensionHttpClient(string serverUrl, string scheme, string token, HttpClient httpClient, bool ownsHttpClient = false)
    {
        _serverUrl = (serverUrl ?? throw new ArgumentNullException(nameof(serverUrl))).TrimEnd('/');
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;

        if (!string.IsNullOrWhiteSpace(scheme) && !string.IsNullOrWhiteSpace(token))
        {
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue(scheme, token);
        }
    }

    private static HttpClient CreateConfiguredHttpClient(TimeSpan? timeout, string? proxy, string? userAgent, bool useSystemProxy = true)
    {
        HttpClientHandler handler = new HttpClientHandler();
        if (!string.IsNullOrWhiteSpace(proxy) && Uri.TryCreate(proxy, UriKind.Absolute, out var proxyUri))
        {
            handler.UseProxy = true;
            handler.Proxy = new WebProxy(proxyUri);
        }
        else if (!useSystemProxy)
        {
            // Direct connection — a system-wide proxy (v2rayN/Clash system-proxy mode etc.)
            // must not intercept extension-server traffic.
            handler.UseProxy = false;
        }

        var client = new HttpClient(handler);
        if (timeout.HasValue) client.Timeout = timeout.Value;
        if (!string.IsNullOrWhiteSpace(userAgent)) client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return client;
    }

    public async Task<HttpResponseDTO<PagedResultDTO<ExtensionDTO>>> QueryExtensionsAsync(
        ExtensionQueryDTO query,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var (response, deserialized) = await SendQueryAsync(usePost: UsePostForQuery, query, cancellationToken);
            if (deserialized) return response;

            // GET-with-body is dropped/rejected by many proxies and some server stacks. Fall
            // back to POST once when the GET path did not yield a parseable response.
            if (!UsePostForQuery && AutoFallbackToPost)
            {
                (response, deserialized) = await SendQueryAsync(usePost: true, query, cancellationToken);
                if (deserialized) return response;
            }

            return response;
        }
        catch (Exception ex)
        {
            // GET-with-body can be rejected by the client stack or the connection before any
            // response exists; for such transports the POST path is the working one.
            if (!UsePostForQuery && AutoFallbackToPost && ex is not OperationCanceledException)
            {
                try
                {
                    var (response, deserialized) = await SendQueryAsync(usePost: true, query, cancellationToken);
                    if (deserialized) return response;
                }
                catch (Exception postEx)
                {
                    return new HttpResponseDTO<PagedResultDTO<ExtensionDTO>>
                    {
                        Message = $"Query failed: GET: {ex.Message}; POST: {postEx.Message}",
                        Code = "QUERY_ERROR"
                    };
                }
            }

            return new HttpResponseDTO<PagedResultDTO<ExtensionDTO>>
            {
                Message = $"Query failed: {ex.Message}",
                Code = "QUERY_ERROR"
            };
        }
    }

    private async Task<(HttpResponseDTO<PagedResultDTO<ExtensionDTO>> Response, bool Deserialized)> SendQueryAsync(
        bool usePost,
        ExtensionQueryDTO query,
        CancellationToken cancellationToken)
    {
        var url = $"{_serverUrl}/Query";
        var json = JsonConvert.SerializeObject(query);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var httpMethod = usePost ? HttpMethod.Post : HttpMethod.Get;
        var request = new HttpRequestMessage(httpMethod, url)
        {
            Content = content
        };

        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseJson = await ReadAsStringAsync(response.Content, cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            HttpResponseDTO<PagedResultDTO<ExtensionDTO>>? result = null;
            try
            {
                result = JsonConvert.DeserializeObject<HttpResponseDTO<PagedResultDTO<ExtensionDTO>>>(responseJson);
            }
            catch (JsonException)
            {
                // Body-dropping proxies answer with HTML/empty payloads — treat as unparseable
                // so the POST fallback (if enabled) can retry.
            }

            if (result != null)
            {
                result.StatusCode = (int)response.StatusCode;
                return (result, true);
            }

            return (new HttpResponseDTO<PagedResultDTO<ExtensionDTO>>
            {
                Message = "Failed to deserialize response",
                StatusCode = (int)response.StatusCode
            }, false);
        }

        return (new HttpResponseDTO<PagedResultDTO<ExtensionDTO>>
        {
            Message = $"HTTP {response.StatusCode}: {responseJson}",
            StatusCode = (int)response.StatusCode
        }, false);
    }

    private static async Task<string> ReadAsStringAsync(HttpContent content, CancellationToken cancellationToken)
    {
        // netstandard2.0 has no ReadAsStringAsync(CancellationToken) — read the stream manually.
        using (var stream = await content.ReadAsStreamAsync())
        using (var reader = new StreamReader(stream))
        {
            return await reader.ReadToEndAsync2(cancellationToken);
        }
    }

    public async Task<bool> DownloadExtensionAsync(
        string extensionId,
        string savePath,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var result = await DownloadExtensionWithResultAsync(extensionId, savePath, progress, cancellationToken);
        return result.Success;
    }

    /// <summary>
    /// Download an extension package with detailed error classification.
    /// Supports HTTP Range resume. A resume is only performed when the server responds with
    /// 206 PartialContent; a plain 200 restarts the file from scratch (this prevents the
    /// "full body appended to a partial file" corruption). 416 responses are validated against
    /// the server-declared total size before being treated as "already downloaded".
    /// </summary>
    public async Task<DownloadResult> DownloadExtensionWithResultAsync(
        string extensionId,
        string savePath,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const int maxAttempts = 2;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var resumed = false;
            long offset = 0;

            try
            {
                var url = $"{_serverUrl}/Download/{extensionId}";

                var request = new HttpRequestMessage(HttpMethod.Get, url);

                if (attempt == 1 && File.Exists(savePath))
                {
                    var existingLength = new FileInfo(savePath).Length;
                    if (existingLength > 0)
                    {
                        request.Headers.Range = new RangeHeaderValue(existingLength, null);
                        resumed = true;
                    }
                }

                var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // 416: range not satisfiable. Treat as complete only when the local file
                    // length matches the server-declared total size.
                    var total = GetRangeTotal(response);
                    if (total.HasValue && File.Exists(savePath) && new FileInfo(savePath).Length == total.Value)
                    {
                        return DownloadResult.Ok();
                    }

                    // Local file doesn't match (corrupt or larger than the server copy) — restart.
                    response.Dispose();
                    if (File.Exists(savePath)) File.Delete(savePath);
                    continue;
                }

                var isPartial = response.StatusCode == HttpStatusCode.PartialContent;
                if (!response.IsSuccessStatusCode && !isPartial)
                {
                    var errorType = (int)response.StatusCode >= 500
                        ? DownloadErrorType.ServerError
                        : DownloadErrorType.ClientError;

                    return DownloadResult.Fail(
                        errorType,
                        $"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}",
                        (int)response.StatusCode);
                }

                if (isPartial && resumed)
                {
                    // A 206 alone does not establish that the body starts where the file ends:
                    // verify the range the server actually sent before appending anything.
                    var rangeStart = GetRangeStart(response);
                    var expectedStart = new FileInfo(savePath).Length;
                    if (rangeStart.HasValue && rangeStart.Value != expectedStart)
                    {
                        // The server sent a different window (e.g. bytes 0-7/8 for a 3-byte
                        // file): appending would corrupt the file, so restart from scratch.
                        GeneralTracer.Warn(
                            $"ExtensionHttpClient: the server answered a range starting at {rangeStart.Value}, " +
                            $"but the local file ends at {expectedStart}; restarting the download of '{extensionId}' from scratch.");
                        response.Dispose();
                        if (File.Exists(savePath)) File.Delete(savePath);
                        continue;
                    }

                    // Proper resume: server honored the Range (or its 206 is unlabelled and the
                    // body is treated as the remainder, as before).
                    offset = expectedStart;
                }
                else
                {
                    // Server ignored the Range and sent the full content (200). Never append —
                    // truncate and restart so the file is not corrupted.
                    resumed = false;
                    offset = 0;
                }

                var totalBytes = response.Content.Headers.ContentLength ?? 0;
                var expectedTotal = offset + totalBytes; // total file size when known
                var downloadedBytes = offset;

                var fileMode = resumed ? FileMode.Append : FileMode.Create;
                using (var stream = await response.Content.ReadAsStreamAsync())
                using (var fileStream = new FileStream(savePath, fileMode, FileAccess.Write, FileShare.None, 81920, true))
                {
                    var buffer = new byte[81920];
                    int bytesRead;

                    while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken);
                        downloadedBytes += bytesRead;

                        if (expectedTotal > 0)
                        {
                            var percentage = (int)((downloadedBytes * 100) / expectedTotal);
                            progress?.Report(Math.Min(percentage, 100));
                        }
                    }
                }

                return DownloadResult.Ok();
            }
            catch (OperationCanceledException)
            {
                return DownloadResult.Fail(DownloadErrorType.Cancelled, "Download was cancelled.");
            }
            catch (HttpRequestException ex)
            {
                return DownloadResult.Fail(DownloadErrorType.NetworkError, ex.Message);
            }
            catch (IOException ex)
            {
                return DownloadResult.Fail(DownloadErrorType.IoError, ex.Message);
            }
            catch (Exception ex)
            {
                return DownloadResult.Fail(DownloadErrorType.Unknown, ex.Message);
            }
        }

        return DownloadResult.Fail(DownloadErrorType.IoError, "Download could not be completed after retry.");
    }

    /// <summary>
    /// Extracts the total size from a Content-Range response header (e.g. "bytes */1234" or "bytes 5-99/1234").
    /// </summary>
    private static long? GetRangeTotal(HttpResponseMessage response)
    {
        var contentRange = response.Content?.Headers?.ContentRange;
        if (contentRange != null && contentRange.Length.HasValue)
        {
            return contentRange.Length;
        }
        return null;
    }

    /// <summary>
    /// Extracts the start offset of the returned range from a Content-Range header
    /// ("bytes 5-99/1234" → 5); null when the header is absent or unlabelled ("bytes */1234").
    /// </summary>
    private static long? GetRangeStart(HttpResponseMessage response)
    {
        var contentRange = response.Content?.Headers?.ContentRange;
        if (contentRange != null)
        {
            try { return contentRange.From; } catch { /* a malformed header keeps the old behavior */ }
        }
        return null;
    }

    /// <summary>
    /// Disposes the internally managed HttpClient if this instance owns it.
    /// </summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient?.Dispose();
        }
    }
}

/// <summary>
/// Small netstandard2.0 compatibility helpers.
/// </summary>
internal static class HttpClientCompatExtensions
{
    /// <summary>
    /// StreamReader.ReadToEndAsync(CancellationToken) is unavailable on netstandard2.0.
    /// Reads all remaining text honoring the cancellation token.
    /// </summary>
    public static async Task<string> ReadToEndAsync2(this StreamReader reader, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }
}
