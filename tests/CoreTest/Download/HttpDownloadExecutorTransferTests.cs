using System.Net;
using System.Text;
using CoreTest.Shared;
using CoreTest.TestServers;
using GeneralUpdate.Core.Download.Executors;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.Download.Reporting;

namespace CoreTest.Download;

/// <summary>
///     Transfer-path tests for <see cref="HttpDownloadExecutor"/> over a real loopback
///     server: full downloads, Range resume (206), the 416 completeness shortcut, prefix
///     preservation on server errors, inactivity timeouts and cancellation.
/// </summary>
public sealed class HttpDownloadExecutorTransferTests : IDisposable
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes(
        "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF");

    private readonly LocalHttpServer _server = new();
    private readonly TempDirectory _scratch = new("executor-transfer");

    public HttpDownloadExecutorTransferTests()
    {
        _server.Start();
    }

    private HttpDownloadExecutor CreateExecutor(TimeSpan? timeout = null, bool enableResume = true) =>
        new(new HttpClient(), timeout, enableResume);

    private DownloadAsset CreateAsset() =>
        new("pkg.bin", _server.BaseUrl + "pkg.bin", Payload.Length, SHA256: null, Version: "2.0.0");

    private string DestinationPath(string name = "pkg.bin") => _scratch.Child(name);

    [Fact]
    public async Task Full_download_writes_the_exact_payload()
    {
        _server.EnqueueBytes(Payload);

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), DestinationPath());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(Payload.Length, result.DownloadedBytes);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(DestinationPath()));
        Assert.Null(result.FailureCategory);
    }

    [Fact]
    public async Task Resume_sends_a_range_request_and_appends_the_remaining_bytes()
    {
        var prefixLength = 20;
        _server.Responder = request =>
        {
            var range = request.Headers.GetValueOrDefault("Range");
            if (range != $"bytes={prefixLength}-")
                return ScriptedResponse.Json(500, "{}");
            var slice = Payload[prefixLength..];
            return new ScriptedResponse
            {
                Status = 206,
                Body = slice,
                ContentType = "application/octet-stream",
                ExtraHeaders = new Dictionary<string, string>
                {
                    ["Content-Range"] = $"bytes {prefixLength}-{Payload.Length - 1}/{Payload.Length}"
                }
            };
        };
        var destination = DestinationPath();
        await File.WriteAllBytesAsync(destination, Payload[..prefixLength]);

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), destination);

        Assert.True(result.Success, result.ErrorMessage);
        // DownloadedBytes is the cumulative count including the resumed prefix.
        Assert.Equal(Payload.Length, result.DownloadedBytes);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(destination));
        var request = Assert.Single(_server.Requests);
        Assert.Equal($"bytes={prefixLength}-", request.Headers["Range"]);
    }

    [Fact]
    public async Task Resume_restarts_from_scratch_when_the_server_ignores_the_range()
    {
        _server.EnqueueBytes(Payload);
        var destination = DestinationPath();
        await File.WriteAllBytesAsync(destination, Payload[..20]);

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), destination);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(destination));
        Assert.Equal(1, _server.RequestCount);
    }

    [Fact]
    public async Task Four_sixteen_with_matching_length_accepts_the_file_as_complete()
    {
        _server.Responder = _ => new ScriptedResponse
        {
            Status = 416,
            BodyText = "{}",
            ExtraHeaders = new Dictionary<string, string>
            {
                ["Content-Range"] = $"bytes */{Payload.Length}"
            }
        };
        var destination = DestinationPath();
        await File.WriteAllBytesAsync(destination, Payload); // a fully downloaded leftover

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), destination);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(File.Exists(destination), "The complete leftover must be kept.");
        Assert.Equal(Payload, await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public async Task Four_sixteen_with_a_stale_prefix_discards_it_and_fails_retryably()
    {
        _server.Responder = _ => new ScriptedResponse
        {
            Status = 416,
            BodyText = "{}",
            ExtraHeaders = new Dictionary<string, string>
            {
                ["Content-Range"] = $"bytes */{Payload.Length}"
            }
        };
        var destination = DestinationPath();
        // A prefix longer than the entity: stale/oversized and unusable.
        await File.WriteAllBytesAsync(destination, Payload.Concat(new byte[] { 1, 2, 3 }).ToArray());

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), destination);

        Assert.False(result.Success);
        Assert.IsType<HttpRequestException>(result.Error);
        Assert.Equal(FailureCategory.Download, result.FailureCategory);
        Assert.False(File.Exists(destination), "The stale prefix must be discarded.");
    }

    [Fact]
    public async Task Server_error_keeps_the_local_prefix_intact()
    {
        _server.Enqueue(500, "{}");
        var destination = DestinationPath();
        var prefix = Payload[..20];
        await File.WriteAllBytesAsync(destination, prefix);

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), destination);

        Assert.False(result.Success);
        Assert.Equal(prefix, await File.ReadAllBytesAsync(destination));
    }

    [Fact]
    public async Task Dropped_connection_fails_the_transfer()
    {
        // Every request must be answered by an aborted connection (no response bytes
        // at all). A one-shot scripted disconnect is not enough: SocketsHttpHandler
        // transparently retries a request whose connection was closed before any
        // response arrived.
        //
        // Note what "abort" means per platform. On Windows, HttpListenerResponse.Abort
        // resets the connection and the executor surfaces the connection error. On Linux,
        // the managed HttpListener's Abort closes the never-started response gracefully —
        // which actually writes a default 200-with-Content-Length:0 header block first
        // (HttpConnection.Close lazily creates the response stream, whose dispose emits
        // the default headers). The executor's empty-body guard below is what turns that
        // 200-empty into a failure; without it the transfer would "succeed" with 0 bytes.
        _server.Responder = _ => ScriptedResponse.DisconnectAfter();

        var result = await CreateExecutor().ExecuteAsync(CreateAsset(), DestinationPath());

        Assert.False(result.Success);
        Assert.IsType<HttpRequestException>(result.Error);
    }

    [Fact]
    public async Task Inactivity_timeout_surfaces_as_a_timeout_failure()
    {
        _server.EnqueueStalled(TimeSpan.FromSeconds(5));

        var result = await CreateExecutor(TimeSpan.FromSeconds(1))
            .ExecuteAsync(CreateAsset(), DestinationPath());

        Assert.False(result.Success);
        Assert.IsType<TimeoutException>(result.Error);
        Assert.Equal(FailureCategory.Timeout, result.FailureCategory);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_instead_of_returning_a_result()
    {
        _server.EnqueueStalled(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateExecutor().ExecuteAsync(CreateAsset(), DestinationPath(), token: cancellation.Token));
    }

    [Fact]
    public async Task Completion_reports_full_progress()
    {
        _server.EnqueueBytes(Payload);
        var capture = new ProgressCapture();

        await CreateExecutor().ExecuteAsync(CreateAsset(), DestinationPath(), progress: capture);

        var last = capture.Entries[^1];
        Assert.Equal(100, last.Percentage);
        Assert.Equal(DownloadStatus.Completed, last.Status);
        Assert.Equal(Payload.Length, last.BytesDownloaded);
    }

    private sealed class ProgressCapture : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Entries { get; } = new();

        public void Report(DownloadProgress value) => Entries.Add(value);
    }

    public void Dispose()
    {
        _server.Dispose();
        _scratch.Dispose();
    }
}
