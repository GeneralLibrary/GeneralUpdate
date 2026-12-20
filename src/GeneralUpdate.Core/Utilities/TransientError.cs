using System;
using System.Threading.Tasks;
using System.IO;
using System.Net.Http;

namespace GeneralUpdate.Core.Utilities;

/// <summary>
/// Shared transient-failure classification for every retry site (download policy and
/// version-service polling). One decision tree instead of per-caller copies that drift.
/// </summary>
internal static class TransientError
{
    /// <summary>
    /// Returns <c>true</c> when <paramref name="ex"/> is worth retrying: timeouts, transport
    /// failures, corrupt partial data, and the transient HTTP statuses (408/429/5xx).
    /// User cancellation and other 4xx client errors are not retryable.
    /// </summary>
    public static bool IsRetryable(Exception ex)
    {
        // TaskCanceledException derives from OperationCanceledException, so check it
        // first — HttpClient timeouts surface as TaskCanceledException and are retryable.
        if (ex is TaskCanceledException or TimeoutException) return true;
        if (ex is OperationCanceledException) return false;
        if (ex is IOException or InvalidDataException) return true;
        if (ex is HttpRequestException hre)
        {
#if NET5_0_OR_GREATER
            var statusCode = hre.StatusCode;
            if (statusCode.HasValue)
            {
                var code = (int)statusCode.Value;
                // 408 Request Timeout, 429 Too Many Requests and every 5xx are transient.
                return code == 408 || code == 429 || code >= 500;
            }
#endif
            // No status code: the request never reached an HTTP response (connection reset,
            // DNS failure, TLS handshake error). The transport error is usually wrapped in
            // the InnerException chain.
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
            {
                if (inner is System.Net.Sockets.SocketException or IOException) return true;
            }

            // Last resort for runtimes/paths without a status code (netstandard2.0): a
            // deliberately narrow keyword match on transport-flavoured words only — never
            // server-provided body text, which localizes arbitrarily.
            var s = hre.Message ?? "";
            return s.Contains("timeout", StringComparison.OrdinalIgnoreCase)
                || s.Contains("timed out", StringComparison.OrdinalIgnoreCase)
                || s.Contains("connection", StringComparison.OrdinalIgnoreCase)
                || System.Text.RegularExpressions.Regex.IsMatch(s, @"\b(408|429|500|502|503|504)\b(?![\d./])");
        }
        return false;
    }
}
