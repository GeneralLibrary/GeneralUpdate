using System.Net;
using System.Net.Http;
using System.Text;
using GeneralUpdate.Extension.Communication;

namespace ExtensionTest;

/// <summary>
/// Tests for the HTTP download resume logic. A resume must only be performed when the server
/// honors the Range header (206); a plain 200 must restart the file, and 416 must be verified
/// against the server-declared total size before being treated as "already downloaded".
/// </summary>
public class ExtensionHttpClientResumeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly StubHttpHandler _handler;

    public ExtensionHttpClientResumeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ExtHttpTest_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _handler = new StubHttpHandler();
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private ExtensionHttpClient CreateClient()
    {
        return new ExtensionHttpClient(
            "https://server.example",
            scheme: null,
            token: null,
            new HttpClient(_handler),
            ownsHttpClient: false);
    }

    private string PartialFile(string content)
    {
        var path = Path.Combine(_tempDir, "package.zip");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task 续传_服务器返回206_追加剩余内容()
    {
        // Local: "ABC" (3 bytes); server total "ABCDEFGH" (8 bytes) → 206 with "DEFGH".
        var savePath = PartialFile("ABC");
        _handler.Responder = request =>
        {
            Assert.Equal("bytes=3-", request.Headers.Range?.ToString());
            return new StubResponse(HttpStatusCode.PartialContent, "DEFGH")
                .WithHeader("Content-Range", "bytes 3-7/8");
        };

        var client = CreateClient();
        var result = await client.DownloadExtensionWithResultAsync("ext-1", savePath);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("ABCDEFGH", File.ReadAllText(savePath));
    }

    [Fact]
    public async Task 假200_服务器忽略Range_从头重下不追加()
    {
        // Server ignores Range and replies 200 with the FULL content.
        // The old implementation appended the full body onto the partial file → corruption.
        var savePath = PartialFile("ABC");
        _handler.Responder = _ => new StubResponse(HttpStatusCode.OK, "ABCDEFGH");

        var client = CreateClient();
        var result = await client.DownloadExtensionWithResultAsync("ext-1", savePath);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("ABCDEFGH", File.ReadAllText(savePath));
    }

    [Fact]
    public async Task 续传进度百分比_按完整文件大小计算()
    {
        var savePath = PartialFile("ABC");
        var progress = new SynchronousProgress();

        _handler.Responder = _ => new StubResponse(HttpStatusCode.PartialContent, "DEFGH")
            .WithHeader("Content-Range", "bytes 3-7/8");

        var client = CreateClient();
        await client.DownloadExtensionWithResultAsync("ext-1", savePath, progress);

        // "DEFGH" (5 of 8 bytes) should push progress past the 37% resume mark up to 100%.
        // Progress<T>.Report posts its callbacks asynchronously, so the download awaiting does
        // not order them; this synchronous probe sees every report in order.
        Assert.DoesNotContain(progress.Reports, p => p > 100);
        Assert.Equal(100, progress.Reports[^1]);
    }

    /// <summary>An IProgress&lt;int&gt; that records synchronously — no race with the awaited download.</summary>
    private sealed class SynchronousProgress : IProgress<int>
    {
        public List<int> Reports { get; } = new();
        public void Report(int value) => Reports.Add(value);
    }

    [Fact]
    public async Task 续传_206的起始偏移与本地不符_删除重下()
    {
        // The review's example: a 3-byte local file, and a server answering 206 with
        // "bytes 0-7/8" — the full body. Appending it would corrupt the file, so the client
        // must restart instead of accepting the range.
        var savePath = PartialFile("ABC");
        var requests = 0;
        _handler.Responder = request =>
        {
            requests++;
            if (requests == 1)
            {
                return new StubResponse(HttpStatusCode.PartialContent, "ABCDEFGH")
                    .WithHeader("Content-Range", "bytes 0-7/8");
            }
            return new StubResponse(HttpStatusCode.OK, "ABCDEFGH");
        };

        var client = CreateClient();
        var result = await client.DownloadExtensionWithResultAsync("ext-1", savePath);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, requests);                 // broken-range probe + full restart
        Assert.Equal("ABCDEFGH", File.ReadAllText(savePath));
    }

    [Fact]
    public async Task 续传_206无ContentRange标注_按剩余内容追加()
    {
        // A 206 without a usable Content-Range cannot be verified; the previous behavior
        // (treat the body as the remainder) is kept so such servers still work.
        var savePath = PartialFile("ABC");
        _handler.Responder = request =>
        {
            Assert.Equal("bytes=3-", request.Headers.Range?.ToString());
            return new StubResponse(HttpStatusCode.PartialContent, "DEFGH");
        };

        var client = CreateClient();
        var result = await client.DownloadExtensionWithResultAsync("ext-1", savePath);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("ABCDEFGH", File.ReadAllText(savePath));
    }

    [Fact]
    public async Task 查询_GET传输失败_回退POST重试()
    {
        // A GET-with-body can be rejected by the client stack or the connection before any
        // response exists; for such transports the POST path is the working one.
        var calls = 0;
        _handler.Responder = request =>
        {
            calls++;
            if (request.Method == HttpMethod.Get)
            {
                throw new HttpRequestException("the connection was reset before a response arrived");
            }
            return new StubResponse(HttpStatusCode.OK,
                "{\"Code\":\"\",\"Body\":{\"Items\":[{\"Id\":\"b\"}],\"TotalCount\":1}}");
        };

        var client = CreateClient();
        var result = await client.QueryExtensionsAsync(new GeneralUpdate.Extension.Common.DTOs.ExtensionQueryDTO());

        Assert.NotNull(result.Body);
        Assert.Equal(1, result.Body!.TotalCount);
        Assert.Equal(2, calls);
        Assert.Equal(HttpMethod.Post, _handler.Requests[1].Method);
    }

    [Fact]
    public async Task Range416_本地大小与服务器一致_视为已完整()
    {
        var savePath = PartialFile("ABCDEFGH");
        _handler.Responder = _ => new StubResponse(HttpStatusCode.RequestedRangeNotSatisfiable, "")
            .WithHeader("Content-Range", "bytes */8");

        var client = CreateClient();
        var result = await client.DownloadExtensionWithResultAsync("ext-1", savePath);

        Assert.True(result.Success);
        Assert.Equal("ABCDEFGH", File.ReadAllText(savePath)); // untouched
        Assert.Single(_handler.Requests); // no retry needed
    }

    [Fact]
    public async Task Range416_本地文件不完整_删除后从头重下()
    {
        var savePath = PartialFile("ABC");
        var requests = 0;
        _handler.Responder = request =>
        {
            requests++;
            if (request.Headers.Range != null)
            {
                return new StubResponse(HttpStatusCode.RequestedRangeNotSatisfiable, "")
                    .WithHeader("Content-Range", "bytes */8");
            }
            return new StubResponse(HttpStatusCode.OK, "ABCDEFGH");
        };

        var client = CreateClient();
        var result = await client.DownloadExtensionWithResultAsync("ext-1", savePath);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(2, requests);          // range probe + full restart
        Assert.Equal("ABCDEFGH", File.ReadAllText(savePath));
    }

    [Fact]
    public async Task 查询_GET成功_不触发POST回退()
    {
        _handler.Responder = request => new StubResponse(HttpStatusCode.OK,
            "{\"Code\":\"\",\"Body\":{\"Items\":[],\"TotalCount\":0}}");

        var client = CreateClient();
        var result = await client.QueryExtensionsAsync(new GeneralUpdate.Extension.Common.DTOs.ExtensionQueryDTO());

        Assert.Equal(200, result.StatusCode);
        Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, _handler.Requests[0].Method);
    }

    [Fact]
    public async Task 查询_GET响应无法解析_回退POST重试()
    {
        var calls = 0;
        _handler.Responder = request =>
        {
            calls++;
            if (request.Method == HttpMethod.Get)
            {
                // Body-dropping proxies typically answer GET-with-body with an empty/invalid payload.
                return new StubResponse(HttpStatusCode.OK, "not-json");
            }
            return new StubResponse(HttpStatusCode.OK,
                "{\"Code\":\"\",\"Body\":{\"Items\":[{\"Id\":\"a\"}],\"TotalCount\":1}}");
        };

        var client = CreateClient();
        var result = await client.QueryExtensionsAsync(new GeneralUpdate.Extension.Common.DTOs.ExtensionQueryDTO());

        Assert.NotNull(result.Body);
        Assert.Equal(1, result.Body!.TotalCount);
        Assert.Equal(2, calls);
        Assert.Equal(HttpMethod.Post, _handler.Requests[1].Method);
    }

    [Fact]
    public async Task 查询_禁用回退_仅GET一次()
    {
        _handler.Responder = _ => new StubResponse(HttpStatusCode.OK, "not-json");

        var client = CreateClient();
        client.AutoFallbackToPost = false;
        var result = await client.QueryExtensionsAsync(new GeneralUpdate.Extension.Common.DTOs.ExtensionQueryDTO());

        Assert.Single(_handler.Requests);
        Assert.Null(result.Body);
        Assert.Contains("Failed to deserialize", result.Message, StringComparison.Ordinal);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Responder(request));
        }
    }

    private sealed class StubResponse
    {
        private readonly HttpResponseMessage _response;

        public StubResponse(HttpStatusCode statusCode, string content)
        {
            _response = new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }

        /// <summary>Adds a header to the correct collection (Content-Range etc. are content headers).</summary>
        public StubResponse WithHeader(string name, string value)
        {
            _response.Content.Headers.TryAddWithoutValidation(name, value);
            return this;
        }

        public static implicit operator HttpResponseMessage(StubResponse response) => response._response;
    }
}
