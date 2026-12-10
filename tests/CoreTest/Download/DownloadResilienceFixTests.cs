using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using GeneralUpdate.Core.Download;
using GeneralUpdate.Core.Download.Executors;
using GeneralUpdate.Core.Download.Models;
using GeneralUpdate.Core.Download.Orchestrators;
using GeneralUpdate.Core.Download.Policy;

using HttpDownloadExecutor = GeneralUpdate.Core.Download.Executors.HttpDownloadExecutor;

namespace CoreTest.Download;

/// <summary>
/// Covers the download-resilience fixes:
/// 416 resume handling, transient-error retries driven by the retry policy,
/// corrupt-partial deletion on checksum failure with full re-download, and
/// unsafe package-name rejection.
/// </summary>
public class DownloadResilienceFixTests
{
    private static string Sha256Hex(string content)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    // ── 416: fully downloaded leftover is accepted, not deleted ──

    [Fact]
    public async Task Resume_416_MatchingEntityLength_TreatedAsComplete()
    {
        var complete = "hello world"; // 11 bytes
        var handler = new SequenceHandler(new[]
        {
            new SequenceHandler.Step(HttpStatusCode.RequestedRangeNotSatisfiable, "", entityLength: complete.Length)
        });
        var client = new HttpClient(handler);
        var executor = new HttpDownloadExecutor(client, TimeSpan.FromSeconds(30), enableResume: true);
        var asset = new DownloadAsset("file.zip", "http://example.com/file.zip", complete.Length, null, "1.0");
        var dest = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
        File.WriteAllText(dest, complete);
        try
        {
            var result = await executor.ExecuteAsync(asset, dest);
            Assert.True(result.Success);
            Assert.Equal(complete.Length, result.DownloadedBytes);
            Assert.Equal(complete, File.ReadAllText(dest));
            Assert.Equal(1, handler.RequestCount);
        }
        finally { if (File.Exists(dest)) File.Delete(dest); }
    }

    [Fact]
    public async Task Resume_416_LengthMismatch_DeletesPrefixAndFailsForRetry()
    {
        var handler = new SequenceHandler(new[]
        {
            new SequenceHandler.Step(HttpStatusCode.RequestedRangeNotSatisfiable, "", entityLength: 20)
        });
        var client = new HttpClient(handler);
        var executor = new HttpDownloadExecutor(client, TimeSpan.FromSeconds(30), enableResume: true);
        var asset = new DownloadAsset("file.zip", "http://example.com/file.zip", 20, null, "1.0");
        var dest = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
        File.WriteAllText(dest, "9bytes!!"); // 9 bytes — mismatches advertised entity length 20
        try
        {
            var result = await executor.ExecuteAsync(asset, dest);
            Assert.False(result.Success);
            Assert.False(File.Exists(dest)); // corrupt/oversized prefix is dropped
        }
        finally { if (File.Exists(dest)) File.Delete(dest); }
    }

    // ── Retry policy actually re-invokes the download on transient 5xx ──

    [Fact]
    public async Task Orchestrator_RetriesTransientServerError_ThenSucceeds()
    {
        var handler = new SequenceHandler(new[]
        {
            new SequenceHandler.Step(HttpStatusCode.InternalServerError, ""),
            new SequenceHandler.Step(HttpStatusCode.BadGateway, ""),
            new SequenceHandler.Step(HttpStatusCode.OK, "payload")
        });
        var client = new HttpClient(handler);
        var options = new DownloadOrchestratorOptions
        {
            RetryCount = 3,
            RetryInterval = TimeSpan.FromMilliseconds(1),
            VerifyChecksum = false,
            EnableResume = false
        };
        var orchestrator = new DefaultDownloadOrchestrator(
            client, options, new DefaultRetryPolicy(3, TimeSpan.FromMilliseconds(1)));

        var destDir = Path.Combine(Path.GetTempPath(), "gu-resume-fix-" + Guid.NewGuid().ToString("N"));
        var asset = new DownloadAsset("file.zip", "http://example.com/file.zip", 7, null, "1.0");
        try
        {
            var report = await orchestrator.ExecuteAsync(new DownloadPlan(new[] { asset }, false), destDir);
            Assert.Equal(0, report.FailedCount);
            Assert.Equal(3, handler.RequestCount); // two 5xx retried, third succeeded
            Assert.Equal("payload", await File.ReadAllTextAsync(Path.Combine(destDir, "file.zip")));
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    [Fact]
    public async Task Orchestrator_DoesNotRetryPermanentClientError()
    {
        var handler = new SequenceHandler(new[]
        {
            new SequenceHandler.Step(HttpStatusCode.NotFound, "")
        });
        var client = new HttpClient(handler);
        var options = new DownloadOrchestratorOptions
        {
            RetryCount = 3,
            RetryInterval = TimeSpan.FromMilliseconds(1),
            VerifyChecksum = false,
            EnableResume = false
        };
        var orchestrator = new DefaultDownloadOrchestrator(
            client, options, new DefaultRetryPolicy(3, TimeSpan.FromMilliseconds(1)));

        var destDir = Path.Combine(Path.GetTempPath(), "gu-resume-fix-" + Guid.NewGuid().ToString("N"));
        var asset = new DownloadAsset("file.zip", "http://example.com/file.zip", 0, null, "1.0");
        try
        {
            var report = await orchestrator.ExecuteAsync(new DownloadPlan(new[] { asset }, false), destDir);
            Assert.Equal(1, report.FailedCount);
            Assert.Equal(1, handler.RequestCount); // 404 is not retried
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    // ── Checksum failure deletes the corrupt partial, then re-downloads ──

    [Fact]
    public async Task Orchestrator_VerifyFailure_DeletesCorruptFileAndRedownloads()
    {
        const string good = "good-content";
        var handler = new SequenceHandler(new[]
        {
            new SequenceHandler.Step(HttpStatusCode.OK, "corruptbytes123"),
            new SequenceHandler.Step(HttpStatusCode.OK, good)
        });
        var client = new HttpClient(handler);
        var options = new DownloadOrchestratorOptions
        {
            RetryCount = 3,
            RetryInterval = TimeSpan.FromMilliseconds(1),
            VerifyChecksum = true,
            EnableResume = false
        };
        var orchestrator = new DefaultDownloadOrchestrator(
            client, options, new DefaultRetryPolicy(3, TimeSpan.FromMilliseconds(1)));

        var destDir = Path.Combine(Path.GetTempPath(), "gu-resume-fix-" + Guid.NewGuid().ToString("N"));
        var asset = new DownloadAsset("file.zip", "http://example.com/file.zip", good.Length, Sha256Hex(good), "1.0");
        try
        {
            var report = await orchestrator.ExecuteAsync(new DownloadPlan(new[] { asset }, false), destDir);
            Assert.Equal(0, report.FailedCount);
            Assert.Equal(2, handler.RequestCount);
            Assert.Equal(good, await File.ReadAllTextAsync(Path.Combine(destDir, "file.zip")));
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    // ── Unsafe server-provided file names never leave the download directory ──

    [Fact]
    public async Task Orchestrator_UnsafePackageName_FailsAssetWithoutWriting()
    {
        var handler = new SequenceHandler(new[]
        {
            new SequenceHandler.Step(HttpStatusCode.OK, "x")
        });
        var client = new HttpClient(handler);
        var options = new DownloadOrchestratorOptions
        {
            RetryCount = 1,
            VerifyChecksum = false,
            EnableResume = false
        };
        var orchestrator = new DefaultDownloadOrchestrator(client, options);
        var destDir = Path.Combine(Path.GetTempPath(), "gu-resume-fix-" + Guid.NewGuid().ToString("N"));
        var asset = new DownloadAsset("..\\..\\evil.zip", "http://example.com/evil.zip", 1, null, "1.0");
        try
        {
            var report = await orchestrator.ExecuteAsync(new DownloadPlan(new[] { asset }, false), destDir);
            Assert.Equal(1, report.FailedCount);
            Assert.Equal(0, handler.RequestCount); // never attempted a download
        }
        finally { if (Directory.Exists(destDir)) Directory.Delete(destDir, true); }
    }

    /// <summary>Stateful mock handler returning a scripted response per request.</summary>
    private sealed class SequenceHandler : HttpMessageHandler
    {
        public record Step(HttpStatusCode Status, string Content, long? entityLength = null);

        private readonly Queue<Step> _steps;
        public int RequestCount { get; private set; }

        public SequenceHandler(IReadOnlyList<Step> steps) => _steps = new Queue<Step>(steps);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            RequestCount++;
            var step = _steps.Count > 0 ? _steps.Dequeue() : new Step(HttpStatusCode.OK, "");
            var response = new HttpResponseMessage(step.Status)
            {
                Content = new StringContent(step.Content)
            };
            response.Content.Headers.ContentLength = step.Content.Length;
            if (step.entityLength.HasValue)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, step.entityLength.Value - 1, step.entityLength.Value);
            return Task.FromResult(response);
        }
    }
}
