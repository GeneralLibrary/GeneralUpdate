using System.Net;
using CoreTest.Shared;
using CoreTest.TestServers;
using GeneralUpdate.Core.Configuration;
using GeneralUpdate.Core.Network;
using GeneralUpdate.Core.Security;

namespace CoreTest.Network;

/// <summary>
///     Direct integration tests for the real <see cref="VersionService"/> HTTP layer —
///     replacing the previous tests that mirrored the retry logic by hand. Requests run
///     through <see cref="LocalHttpServer"/> so the retry classification, request shape
///     and response parsing are exercised against the actual implementation.
/// </summary>
public class VersionServiceHttpTests : IDisposable
{
    private readonly LocalHttpServer _server = new();

    public VersionServiceHttpTests()
    {
        _server.Start();
    }

    private static Task<VersionRespDTO> ValidateAsync(string url, CancellationToken token = default) =>
        VersionService.Validate(url, "1.0.0", AppType.Client, "test-key", PlatformType.Windows, "prod-1",
            scheme: "bearer", token: "tok-1", authScheme: AuthScheme.Bearer, ct: token);

    [Fact]
    public async Task Successful_validate_posts_the_version_parameters_and_parses_the_response()
    {
        _server.EnqueueJson("{\"code\":200,\"body\":[{\"version\":\"2.0.0\"}]}");

        var response = await ValidateAsync(_server.BaseUrl);

        var request = Assert.Single(_server.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("application/json", request.Headers["Accept"]);
        Assert.Equal("Bearer tok-1", request.Headers["Authorization"]);
        var body = TestJson.Parse(request.BodyText);
        Assert.Equal("1.0.0", body.GetProperty("version").GetString());
        Assert.Equal((int)AppType.Client, body.GetProperty("appType").GetInt32());
        Assert.Equal("test-key", body.GetProperty("appKey").GetString());
        Assert.Equal((int)PlatformType.Windows, body.GetProperty("platform").GetInt32());
        Assert.Equal("prod-1", body.GetProperty("productId").GetString());
        Assert.Equal(200, response.Code);
        Assert.NotNull(response.Body);
        Assert.Equal("2.0.0", response.Body![0].Version);
    }

    [Fact]
    public async Task Transient_503_is_retried_until_success()
    {
        _server.Enqueue(503, "{\"code\":500,\"body\":null}");
        _server.EnqueueJson("{\"code\":200,\"body\":[]}");

        var response = await ValidateAsync(_server.BaseUrl);

        Assert.Equal(2, _server.RequestCount);
        Assert.Equal(200, response.Code);
    }

    [Fact]
    public async Task Permanent_400_is_not_retried()
    {
        _server.Enqueue(400, "{\"code\":400,\"body\":null}");

        await Assert.ThrowsAsync<HttpRequestException>(() => ValidateAsync(_server.BaseUrl));

        Assert.Equal(1, _server.RequestCount);
    }

    [Fact]
    public async Task Persistent_transient_failure_exhausts_the_retry_budget()
    {
        // Default retry budget is 3 attempts; the exponential backoff waits 1s then 2s.
        _server.Enqueue(503, "{}");
        _server.Enqueue(503, "{}");
        _server.Enqueue(503, "{}");

        await Assert.ThrowsAsync<HttpRequestException>(() => ValidateAsync(_server.BaseUrl));

        Assert.Equal(3, _server.RequestCount);
    }

    [Fact]
    public async Task Caller_cancellation_is_never_retried()
    {
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ValidateAsync(_server.BaseUrl, cancelled));
    }

    [Fact]
    public async Task Json_null_response_surfaces_an_explicit_error()
    {
        _server.EnqueueJson("null");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => ValidateAsync(_server.BaseUrl));

        Assert.Contains("JSON 'null'", failure.Message);
    }

    public void Dispose() => _server.Dispose();
}

/// <summary>
///     A globally registered auth provider takes precedence over the per-call scheme
///     parameters. Runs non-parallel because it mutates <c>HttpClientProvider</c> statics.
/// </summary>
[Collection("NonParallel_HttpClientProvider")]
public class VersionServiceGlobalAuthTests : IDisposable
{
    [Fact]
    public async Task Global_auth_provider_overrides_the_per_call_scheme()
    {
        var previous = HttpClientProvider.DefaultAuthProvider;
        HttpClientProvider.DefaultAuthProvider = new HeaderAuthProvider("X-Test-Global", "global-value");
        try
        {
            using var server = new LocalHttpServer();
            server.Start();
            server.EnqueueJson("{\"code\":200,\"body\":[]}");

            await VersionService.Validate(server.BaseUrl, "1.0.0", AppType.Client, "test-key",
                PlatformType.Windows, "prod-1",
                scheme: "bearer", token: "tok-1", authScheme: AuthScheme.Bearer);

            var request = Assert.Single(server.Requests);
            // Known behaviour (documented, not endorsed): VersionService.SendAsync applies
            // the instance auth first and HttpClientProvider.ApplyAuthAsync re-applies the
            // global provider — and for the static Validate entry point both ARE the global
            // provider, so the header is stamped twice.
            Assert.Equal("global-value, global-value", request.Headers["X-Test-Global"]);
            Assert.True(!request.Headers.ContainsKey("Authorization") ||
                        !request.Headers["Authorization"].StartsWith("Bearer"),
                "The per-call bearer token must not be applied when a global provider is registered.");
        }
        finally
        {
            HttpClientProvider.DefaultAuthProvider = previous;
        }
    }

    /// <summary>Minimal provider that stamps one header — enough to observe injection.</summary>
    private sealed class HeaderAuthProvider : IHttpAuthProvider
    {
        private readonly string _name;
        private readonly string _value;

        public HeaderAuthProvider(string name, string value)
        {
            _name = name;
            _value = value;
        }

        public Task ApplyAuthAsync(HttpRequestMessage request, CancellationToken token)
        {
            request.Headers.TryAddWithoutValidation(_name, _value);
            return Task.CompletedTask;
        }
    }

    public void Dispose()
    {
        // Defensive: never leak a provider into other tests.
        HttpClientProvider.DefaultAuthProvider = null;
    }
}
