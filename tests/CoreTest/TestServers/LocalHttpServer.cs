using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace CoreTest.TestServers;

/// <summary>
///     A recorded inbound request. Bodies are captured fully (tests in this suite exchange
///     small JSON/binary payloads only), and headers are flattened to a case-insensitive
///     dictionary for assertion convenience.
/// </summary>
public sealed class RecordedRequest
{
    public required string Method { get; init; }
    public required string Url { get; init; }
    public required string RawUrl { get; init; }
    public required Dictionary<string, string> Headers { get; init; }
    public required string? ContentType { get; init; }
    public required byte[] Body { get; init; }

    public string BodyText => Encoding.UTF8.GetString(Body);

    public static async Task<RecordedRequest> CaptureAsync(HttpListenerRequest request)
    {
        using var memory = new MemoryStream();
        await request.InputStream.CopyToAsync(memory);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in request.Headers.AllKeys)
            if (key != null)
                headers[key] = request.Headers[key] ?? string.Empty;
        return new RecordedRequest
        {
            Method = request.HttpMethod,
            Url = request.Url?.ToString() ?? string.Empty,
            RawUrl = request.RawUrl,
            Headers = headers,
            ContentType = request.ContentType,
            Body = memory.ToArray()
        };
    }
}

/// <summary>
///     One scripted outbound response. <see cref="Disconnect"/> aborts the connection
///     without sending anything (simulates a dropped transport); <see cref="Delay"/> holds the response
///     back (simulates a slow/stalled server); a custom <see cref="Status"/> plus body covers
///     everything from 206 Range slices to 503 report rejections and 416 responses.
/// </summary>
/// <remarks>
///     Platform quirk to know about: on Windows an aborted response resets the connection,
///     but the managed (Linux/macOS) HttpListener's Abort actually completes the
///     never-started response with default 200/Content-Length:0 headers before closing —
///     a "dropped transport" surfaces to the client as an empty 200 there, and consumers
///     must treat an empty body against a declared non-empty size as a failure themselves.
/// </remarks>
public sealed class ScriptedResponse
{
    public int Status { get; set; } = 200;
    public string ContentType { get; set; } = "application/json";
    public byte[]? Body { get; set; }
    public string? BodyText { get; set; }
    public TimeSpan? Delay { get; set; }
    public bool Disconnect { get; set; }
    public Dictionary<string, string>? ExtraHeaders { get; set; }

    public static ScriptedResponse Json(int status, string json) =>
        new() { Status = status, BodyText = json };

    public static ScriptedResponse Json(string json) => Json(200, json);

    public static ScriptedResponse Bytes(byte[] body, string contentType = "application/octet-stream") =>
        new() { Status = 200, Body = body, ContentType = contentType };

    public static ScriptedResponse DisconnectAfter(TimeSpan? delay = null) =>
        new() { Disconnect = true, Delay = delay };

    public static ScriptedResponse Stalled(TimeSpan delay) => new() { Delay = delay };
}

/// <summary>
///     Scriptable loopback HTTP server used by the transfer/reporting/diagnostics integration
///     tests. Wraps <see cref="HttpListener"/> on a random free port (claimed through a
///     <see cref="TcpListener"/> first, mirroring the durable-attempt E2E) and records every
///     inbound request. Responses come either from a FIFO script queue or from a custom
///     <see cref="Responder"/> callback for protocol-aware behaviour (Range slices, 416,
///     multipart capture).
/// </summary>
public sealed class LocalHttpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly ConcurrentQueue<ScriptedResponse> _scripted = new();
    private readonly SemaphoreSlim _requestSignal = new(0);
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _loop;

    /// <summary>Protocol-aware response override; wins over the script queue when set.</summary>
    public Func<RecordedRequest, ScriptedResponse>? Responder { get; set; }

    public string BaseUrl { get; private set; } = string.Empty;
    public int Port { get; private set; }

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();
    public int RequestCount => _requests.Count;

    public void ClearRequests() => _requests.Clear();

    public void Enqueue(ScriptedResponse response) => _scripted.Enqueue(response);

    public void Enqueue(int status, string jsonBody) => Enqueue(ScriptedResponse.Json(status, jsonBody));

    public void EnqueueJson(string jsonBody) => Enqueue(ScriptedResponse.Json(200, jsonBody));

    /// <summary>Standard update-framework success envelope: {"code":200,"body":true}.</summary>
    public void EnqueueReportAccepted() => EnqueueJson("{\"code\":200,\"body\":true}");

    public void EnqueueBytes(byte[] body, string contentType = "application/octet-stream") =>
        Enqueue(ScriptedResponse.Bytes(body, contentType));

    public void EnqueueDisconnect(TimeSpan? delay = null) => Enqueue(ScriptedResponse.DisconnectAfter(delay));

    public void EnqueueStalled(TimeSpan delay) => Enqueue(ScriptedResponse.Stalled(delay));

    /// <summary>Reserves a random free port and starts the accept loop.</summary>
    public void Start()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        Port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        BaseUrl = $"http://127.0.0.1:{Port}/";
        _listener.Prefixes.Add(BaseUrl);
        _listener.Start();
        _loop = Task.Run(() => LoopAsync(_shutdown.Token));
    }

    /// <summary>Waits for the next inbound request (in arrival order).</summary>
    public async Task<RecordedRequest> NextRequestAsync(TimeSpan timeout)
    {
        while (true)
        {
            if (_requests.TryDequeue(out var request)) return request;
            if (!await _requestSignal.WaitAsync(timeout))
                throw new TimeoutException($"No request arrived on {BaseUrl} within {timeout.TotalSeconds:0}s.");
        }
    }

    /// <summary>Drains until <paramref name="count"/> requests have been recorded.</summary>
    public async Task WaitForRequestCountAsync(int count, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_requests.Count < count)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException(
                    $"Expected {count} requests on {BaseUrl}, saw {_requests.Count} within {timeout.TotalSeconds:0}s.");
            await Task.Delay(20);
        }
    }

    private async Task LoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(30), token);
            }
            catch
            {
                // Listener disposed or shutdown requested — stop serving.
                return;
            }

            await HandleAsync(context, token);
        }
    }

    private async Task HandleAsync(HttpListenerContext context, CancellationToken token)
    {
        ScriptedResponse response;
        RecordedRequest? recorded = null;
        try
        {
            recorded = await RecordedRequest.CaptureAsync(context.Request);
        }
        catch
        {
            context.Response.Abort();
            return;
        }

        _requests.Enqueue(recorded);
        _requestSignal.Release();

        try
        {
            response = Responder?.Invoke(recorded)
                       ?? (_scripted.TryDequeue(out var scripted) ? scripted : new ScriptedResponse());
            if (response.Delay is { } delay)
                await Task.Delay(delay, token);
            if (response.Disconnect)
            {
                context.Response.Abort();
                return;
            }

            var body = response.Body
                       ?? (response.BodyText != null ? Encoding.UTF8.GetBytes(response.BodyText) : []);
            context.Response.StatusCode = response.Status;
            context.Response.ContentType = response.ContentType;
            context.Response.KeepAlive = false;
            if (response.ExtraHeaders != null)
                foreach (var (key, value) in response.ExtraHeaders)
                    context.Response.Headers[key] = value;
            context.Response.ContentLength64 = body.Length;
            if (body.Length > 0)
                await context.Response.OutputStream.WriteAsync(body, token);
            context.Response.Close();
        }
        catch
        {
            try { context.Response.Abort(); } catch { /* the peer already left */ }
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        try { _listener.Close(); } catch { /* already closed */ }
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* loop exited abnormally */ }
        _shutdown.Dispose();
        _requestSignal.Dispose();
    }
}
