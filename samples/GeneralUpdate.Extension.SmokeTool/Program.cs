using System.Net.Http;
using System.Security.Cryptography;
using GeneralUpdate.Extension.Common.DTOs;
using GeneralUpdate.Extension.Communication;
using GeneralUpdate.Extension.Utilities;

// ---------------------------------------------------------------------------
// GeneralUpdate.Extension — server smoke tool (READ-ONLY against the server).
//
// Verifies the parts that unit tests cannot: the REAL server's contract.
//
// Usage:
//   dotnet run -- --server https://host/Extension [--scheme Bearer --token xxx]
//               [--download <extensionId> ...] [--direct]
//
//   --direct   Ignore any system proxy (set when the server must not be proxied)
//
// Checks performed:
//   1. POST /Query      (page 1, size 10)   → parses HttpResponseDTO<PagedResultDTO>
//   2. GET  /Query + body fallback demo     → probes whether GET-with-body works
//   3. /Download/{id}   (per --download)    → resumes from a partial file (206 verified),
//                                             checks Pk zip header, prints SHA256
// Exit code 0 = all checks passed; 1 = at least one failed.
// ---------------------------------------------------------------------------

var server = (string?)null;
var scheme = string.Empty;
var token = string.Empty;
var direct = false;
var downloadIds = new List<string>();

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--server": server = args[++i]; break;
        case "--scheme": scheme = args[++i]; break;
        case "--token": token = args[++i]; break;
        case "--download": downloadIds.Add(args[++i]); break;
        case "--direct": direct = true; break;
    }
}

if (string.IsNullOrWhiteSpace(server))
{
    Console.WriteLine("Usage: GeneralUpdate.Extension.SmokeTool --server <url> [--scheme Bearer --token xxx] [--download id ...] [--direct]");
    return 1;
}

var failures = 0;

// Shared HttpClient: direct mode ignores the OS proxy (v2rayN/Clash system-proxy environments).
var handler = new HttpClientHandler();
if (direct) handler.UseProxy = false;
using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };

using var client = new ExtensionHttpClient(server, scheme, token, httpClient, ownsHttpClient: false)
{
    // Check [1] exists to prove the POST contract of this server; the plain GET probe below
    // covers the legacy transport separately.
    UsePostForQuery = true
};

Console.WriteLine($"Server: {server}");
Console.WriteLine($"Proxy:  {(direct ? "disabled (--direct)" : "system default")}");
Console.WriteLine();

// ---- 1. POST query ------------------------------------------------------------
Console.WriteLine("[1] POST /Query ...");
try
{
    var postResponse = await client.QueryExtensionsAsync(
        new ExtensionQueryDTO { PageNumber = 1, PageSize = 10 });
    Report(postResponse.StatusCode == 200 && postResponse.Body != null,
        $"HTTP {(postResponse.StatusCode?.ToString() ?? "n/a")}, items={postResponse.Body?.Items?.Count() ?? 0}, total={postResponse.Body?.TotalCount ?? 0}",
        postResponse.Message);
}
catch (Exception ex)
{
    Report(false, "request threw", ex.Message);
}

// ---- 2. GET-with-body probe ---------------------------------------------------
Console.WriteLine("[2] GET /Query with body (probe) ...");
var clientProbe = new ExtensionHttpClient(server, scheme, token, httpClient, ownsHttpClient: false)
{
    AutoFallbackToPost = false
};
try
{
    var getResponse = await clientProbe.QueryExtensionsAsync(new ExtensionQueryDTO { PageNumber = 1, PageSize = 10 });
    var usable = getResponse.Body != null;
    Report(usable,
        usable ? "GET-with-body works on this server" : "GET-with-body NOT usable (client auto-falls back to POST — keep AutoFallbackToPost enabled)",
        getResponse.Message);
}
catch (Exception ex)
{
    Report(false, "probe threw", ex.Message);
}

// ---- 3. Download with resume ---------------------------------------------------
foreach (var id in downloadIds)
{
    Console.WriteLine($"[3] /Download/{id} (resume probe) ...");
    var tempDir = Path.Combine(Path.GetTempPath(), "ExtSmokeTool_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    var savePath = Path.Combine(tempDir, $"{id}.zip");

    try
    {
        // Stage a 1-byte partial file so the client sends a Range header.
        await File.WriteAllBytesAsync(savePath, new[] { (byte)'P' });

        // Probe the resume contract directly: the client also succeeds when a server ignores
        // the Range and answers 200, so the raw 206 is what this deployment check verifies.
        long localLength = 1;
        var rangeRequest = new HttpRequestMessage(HttpMethod.Get, $"{server.TrimEnd('/')}/Download/{id}");
        rangeRequest.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(localLength, null);
        using var rangeResponse = await httpClient.SendAsync(rangeRequest, HttpCompletionOption.ResponseHeadersRead);

        var is206 = rangeResponse.StatusCode == System.Net.HttpStatusCode.PartialContent;
        var contentRange = rangeResponse.Content.Headers.ContentRange;
        var startsAtLocalEnd = contentRange?.From == localLength;
        Report(is206 && startsAtLocalEnd,
            is206
                ? (startsAtLocalEnd
                    ? $"206 PartialContent, Content-Range starts at the local end ({localLength} byte(s)) — resume works"
                    : $"206 PartialContent but Content-Range starts at {contentRange?.From?.ToString() ?? "n/a"}, expected {localLength} — resume is broken")
                : $"HTTP {(int)rangeResponse.StatusCode} — the server does not support HTTP Range resume",
            contentRange?.ToString());

        var result = await client.DownloadExtensionWithResultAsync(id, savePath);
        if (!result.Success)
        {
            Report(false, $"download failed ({result.ErrorType})", result.ErrorMessage);
            continue;
        }

        var bytes = await File.ReadAllBytesAsync(savePath);
        var isZip = bytes.Length > 4 && bytes[0] == 'P' && bytes[1] == 'K';
        var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        Report(isZip,
            $"{bytes.Length:N0} bytes, SHA256={sha}",
            isZip ? null : "payload is not a .zip (missing PK header) — server may serve raw bytes");
    }
    catch (Exception ex)
    {
        Report(false, "download threw", ex.Message);
    }
    finally
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;

void Report(bool ok, string detail, string? error)
{
    Console.WriteLine($"    {(ok ? "PASS" : "FAIL")} — {detail}");
    if (!string.IsNullOrEmpty(error))
    {
        Console.WriteLine($"          {error}");
    }
    if (!ok) failures++;
}
