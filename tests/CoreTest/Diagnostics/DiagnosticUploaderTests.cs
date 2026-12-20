using System.Net;
using System.Net.Http;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Diagnostics;
using GeneralUpdate.Core.FileSystem;

namespace CoreTest.Diagnostics;

public class DiagnosticUploaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "diag-uploader-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void TryCreate_requires_an_enabled_valid_endpoint()
    {
        var stateRoot = UpdateStateDirectory.ForInstall(_root);
        Assert.Null(DiagnosticUploader.TryCreate(NewConfig(enabled: false, url: "https://x"), stateRoot, 0));
        Assert.Null(DiagnosticUploader.TryCreate(NewConfig(enabled: true, url: null), stateRoot, 0));
        Assert.Null(DiagnosticUploader.TryCreate(NewConfig(enabled: true, url: "http://insecure"), stateRoot, 0));
        Assert.NotNull(DiagnosticUploader.TryCreate(NewConfig(enabled: true, url: "https://ok"), stateRoot, 0));
        // Server-identity headers/form fields are optional host-side extras.
        Assert.NotNull(DiagnosticUploader.TryCreate(NewConfig(
            enabled: true, url: "https://ok",
            headers: new Dictionary<string, string> { ["X-Tenant-Id"] = "t" },
            formFields: new Dictionary<string, string> { ["AppKey"] = "k" }), stateRoot, 0));
    }

    [Fact]
    public async Task FlushAsync_uploads_confirmed_bundles_and_deletes_local_files()
    {
        var diagnostics = CreateUploader(out var responses);
        var uploader = _uploader!;

        uploader.Capture(new DiagnosticFailureContext
        {
            Phase = "Apply", RecordId = 303, RecordType = 1, ClientVersion = "1.0.0",
        });
        Assert.Single(Directory.GetFiles(diagnostics, "*.zip"));

        responses.Enqueue(StubHandler.Confirmed);
        await uploader.FlushAsync();

        Assert.Empty(Directory.GetFiles(diagnostics, "*.zip"));
        Assert.Empty(Directory.GetFiles(diagnostics, "*.meta.json"));
    }

    [Fact]
    public async Task FlushAsync_keeps_bundles_when_the_server_does_not_confirm()
    {
        var diagnostics = CreateUploader(out var responses);
        var uploader = _uploader!;

        uploader.Capture(new DiagnosticFailureContext { Phase = "Download", ClientVersion = "1.0.0" });
        Assert.Single(Directory.GetFiles(diagnostics, "*.zip"));

        responses.Enqueue(StubHandler.ServiceUnavailable);
        await uploader.FlushAsync();
        Assert.Single(Directory.GetFiles(diagnostics, "*.zip"));

        responses.Enqueue(StubHandler.Confirmed);
        await uploader.FlushAsync();
        Assert.Empty(Directory.GetFiles(diagnostics, "*.zip"));
    }

    // ────────────────────────── helpers ──────────────────────────

    private string CreateUploader(out Queue<Func<string, HttpResponseMessage>> responses)
    {
        var stateRoot = UpdateStateDirectory.ForInstall(_root);
        var diagnostics = UpdateStateDirectory.DiagnosticsDirectory(stateRoot);
        var queue = new Queue<Func<string, HttpResponseMessage>>();
        responses = queue;
        _httpClient = new HttpClient(new StubHandler(() => queue.Dequeue()))
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        _uploader = new DiagnosticUploader(
            diagnostics,
            new ArtifactUploadClient(_httpClient, new Uri("https://upload.test/Fault/UploadArtifact")),
            _httpClient, "App", "2.0.0", 0, TimeSpan.FromHours(24));
        return diagnostics;
    }

    private static UpdateContext NewConfig(bool enabled, string? url,
        Dictionary<string, string>? headers = null,
        Dictionary<string, string>? formFields = null) => new()
    {
        DiagnosticUploadEnabled = enabled,
        DiagnosticUploadUrl = url,
        DiagnosticUploadHeaders = headers,
        DiagnosticUploadFormFields = formFields,
        MainAppName = "App",
    };

    public void Dispose()
    {
        _uploader?.Dispose();
        _httpClient?.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private HttpClient? _httpClient;
    private DiagnosticUploader? _uploader;

    /// <summary>
    /// Test server: echoes the request's Guid as artifactId so the client's
    /// business-confirmation check passes; the queue supplies per-request outcomes.
    /// </summary>
    private sealed class StubHandler(Func<Func<string, HttpResponseMessage>> next) : HttpMessageHandler
    {
        public static Func<string, HttpResponseMessage> Confirmed => guid => new(HttpStatusCode.OK)
        {
            // No contentSha256 echo — a legacy server; acceptance still retires the bundle.
            Content = new StringContent(
                "{\"code\":200,\"isSuccess\":true,\"body\":{\"artifactId\":\"" + guid +
                "\",\"duplicate\":false,\"parsed\":true}}"),
        };

        public static Func<string, HttpResponseMessage> ServiceUnavailable =>
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content != null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : string.Empty;
            return next()(ExtractGuid(body) ?? string.Empty);
        }

        private static string? ExtractGuid(string body)
        {
            const string marker = "name=Guid";
            var index = body.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0) return null;
            var start = body.IndexOf("\r\n\r\n", index, StringComparison.Ordinal);
            if (start < 0) return null;
            start += 4;
            var end = body.IndexOf("\r\n--", start, StringComparison.Ordinal);
            if (end < 0) return null;
            var value = body[start..end].Trim();
            return Guid.TryParseExact(value, "D", out _) ? value : null;
        }
    }
}
