using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using GeneralUpdate.Core.Utilities;

namespace CoreTest.Utilities;

/// <summary>
///     Direct tests for the real transient-failure decision tree. These exist because the
///     previous retry tests mirrored this logic by hand — a change to the implementation
///     would never fail them.
/// </summary>
public class TransientErrorTests
{
    [Fact]
    public void TaskCanceled_is_retryable_because_httpclient_timeouts_surface_as_it()
    {
        Assert.True(TransientError.IsRetryable(new TaskCanceledException()));
    }

    [Fact]
    public void Timeout_is_retryable()
    {
        Assert.True(TransientError.IsRetryable(new TimeoutException()));
    }

    [Fact]
    public void Caller_cancellation_is_never_retryable()
    {
        Assert.False(TransientError.IsRetryable(new OperationCanceledException()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Io_and_corrupt_data_failures_are_retryable(bool asInvalidData)
    {
        Exception failure = asInvalidData
            ? new InvalidDataException("partial data")
            : new IOException("disk hiccup");
        Assert.True(TransientError.IsRetryable(failure));
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestTimeout, true)]        // 408
    [InlineData(HttpStatusCode.TooManyRequests, true)]       // 429
    [InlineData(HttpStatusCode.InternalServerError, true)]   // 500
    [InlineData(HttpStatusCode.BadGateway, true)]            // 502
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]    // 503
    [InlineData(HttpStatusCode.GatewayTimeout, true)]        // 504
    [InlineData(HttpStatusCode.BadRequest, false)]           // 400
    [InlineData(HttpStatusCode.Unauthorized, false)]         // 401
    [InlineData(HttpStatusCode.Forbidden, false)]            // 403
    [InlineData(HttpStatusCode.NotFound, false)]             // 404
    [InlineData(HttpStatusCode.Conflict, false)]             // 409
    public void Http_status_classification(HttpStatusCode status, bool retryable)
    {
        var failure = new HttpRequestException("server answered", null, status);
        Assert.Equal(retryable, TransientError.IsRetryable(failure));
    }

    [Fact]
    public void Transport_failure_without_status_code_is_retryable()
    {
        var failure = new HttpRequestException("connection reset", new SocketException());
        Assert.True(TransientError.IsRetryable(failure));
    }

    [Fact]
    public void Nested_transport_failure_is_retryable()
    {
        var failure = new HttpRequestException("request failed",
            new IOException("the connection was closed", new SocketException()));
        Assert.True(TransientError.IsRetryable(failure));
    }

    [Theory]
    [InlineData("The request timed out due to a slow proxy", true)]
    [InlineData("connection was aborted before completion", true)]
    [InlineData("An error occurred while sending the request: 503 first byte", true)]
    [InlineData("Response status code does not indicate success: 404 (Not Found)", false)]
    [InlineData("A task was canceled without further explanation", false)]
    public void Keyword_fallback_without_status_code(string message, bool retryable)
    {
        var failure = new HttpRequestException(message);
        Assert.Equal(retryable, TransientError.IsRetryable(failure));
    }

    [Fact]
    public void Unrelated_exceptions_are_not_retryable()
    {
        Assert.False(TransientError.IsRetryable(new InvalidOperationException("logic error")));
        Assert.False(TransientError.IsRetryable(new JsonException()));
        Assert.False(TransientError.IsRetryable(new NullReferenceException()));
    }
}
