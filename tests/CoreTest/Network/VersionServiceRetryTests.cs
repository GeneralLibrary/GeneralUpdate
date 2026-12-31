using System.Net;
using GeneralUpdate.Core.Network;
using GeneralUpdate.Core.Utilities;

namespace CoreTest.Network;

/// <summary>
///     Retry-classification tests for the version-service HTTP layer. These used to mirror
///     the classification logic by hand (so changes to the real implementation could never
///     fail them); they now exercise <see cref="TransientError"/> — the single decision
///     tree that <see cref="VersionService"/> actually consults — directly.
///     The end-to-end retry behaviour (budget, backoff, request counts) is covered by
///     <see cref="VersionServiceHttpTests"/> against a real loopback server.
/// </summary>
public class VersionServiceRetryTests
{
    [Fact]
    public void IsRetryable_OperationCanceledException_ReturnsFalse()
    {
        Assert.False(TransientError.IsRetryable(new OperationCanceledException("cancel")));
    }

    [Fact]
    public void IsRetryable_TaskCanceledException_ReturnsTrue()
    {
        // HttpClient timeouts surface as TaskCanceledException and MUST be retried; the
        // caller-cancellation case is filtered by VersionService.ShouldRetry before this
        // decision tree is consulted.
        Assert.True(TransientError.IsRetryable(new TaskCanceledException("timeout")));
    }

    [Fact]
    public void IsRetryable_TimeoutException_ReturnsTrue()
    {
        Assert.True(TransientError.IsRetryable(new TimeoutException("timeout")));
    }

    [Fact]
    public void IsRetryable_IOException_ReturnsTrue()
    {
        Assert.True(TransientError.IsRetryable(new IOException("network down")));
    }

    [Fact]
    public void IsRetryable_HttpRequestExceptionWithoutTimeout_ReturnsFalse()
    {
        Assert.False(TransientError.IsRetryable(new HttpRequestException("Forbidden 403")));
        Assert.False(TransientError.IsRetryable(new HttpRequestException("Not Found 404")));
    }

    [Fact]
    public void IsRetryable_Connection_refused_keyword_is_treated_as_transport_failure()
    {
        // The keyword fallback on runtimes/paths without a status code treats
        // connection-flavoured messages as transient — the handshake never completed.
        Assert.True(TransientError.IsRetryable(new HttpRequestException("Connection refused")));
    }

    [Fact]
    public void IsRetryable_TransientHttpStatuses_ReturnTrue()
    {
        Assert.True(TransientError.IsRetryable(new HttpRequestException(
            "server busy", null, HttpStatusCode.ServiceUnavailable)));
        Assert.True(TransientError.IsRetryable(new HttpRequestException(
            "slow", null, HttpStatusCode.RequestTimeout)));
    }

    [Fact]
    public void IsRetryable_InvalidOperationException_ReturnsFalse()
    {
        Assert.False(TransientError.IsRetryable(new InvalidOperationException("boom")));
    }

    [Fact]
    public void IsRetryable_NullReferenceException_ReturnsFalse()
    {
        Assert.False(TransientError.IsRetryable(new NullReferenceException()));
    }

    [Fact]
    public void HttpClientProvider_Shared_ReturnsSameInstance()
    {
        var client1 = HttpClientProvider.Shared;
        var client2 = HttpClientProvider.Shared;
        Assert.Same(client1, client2);
    }

    [Fact]
    public void HttpClientProvider_Shared_IsNotNull()
    {
        Assert.NotNull(HttpClientProvider.Shared);
    }
}
