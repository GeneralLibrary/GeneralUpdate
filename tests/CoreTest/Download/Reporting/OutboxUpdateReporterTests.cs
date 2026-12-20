using System.Net;
using System.Net.Http;
using GeneralUpdate.Core.Download.Reporting;

namespace CoreTest.Download.Reporting;

public class OutboxUpdateReporterTests : IDisposable
{
    private readonly string _queue = Path.Combine(Path.GetTempPath(), "outbox-reporter-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ReportAsync_persists_then_drains_the_queue()
    {
        var deliveries = new List<string>();
        var handler = new StubHandler(deliveries, HttpStatusCode.OK);
        var reporter = new OutboxUpdateReporter(_queue,
            new HttpUpdateReporter(new HttpClient(handler), "http://localhost/report"));

        await reporter.ReportAsync(new UpdateReport(42, (int)UpdateStatus.Success, 1));

        await WaitForDeliveryAsync(deliveries, expectedCount: 1);
        Assert.Single(deliveries);
        Assert.Contains("\"recordId\":42", deliveries[0]);
    }

    [Fact]
    public async Task A_failed_send_keeps_the_report_queued_for_replay()
    {
        var deliveries = new List<string>();
        var handler = new StubHandler(deliveries, HttpStatusCode.ServiceUnavailable);
        var reporter = new OutboxUpdateReporter(_queue,
            new HttpUpdateReporter(new HttpClient(handler), "http://localhost/report"));

        await reporter.ReportAsync(new UpdateReport(7, (int)UpdateStatus.Failure, 1));

        // The write-ahead enqueue always succeeds; the failed background drain keeps
        // the file for the next replay. Wait until the drain attempted one delivery.
        await WaitForDeliveryAsync(deliveries, expectedCount: 1);
        Assert.True(Directory.GetFiles(_queue, "*.json").Length == 1, "The failed report was not retained.");

        // A later replay over a healthy endpoint delivers and retires the report.
        handler.Simulate(HttpStatusCode.OK);
        await reporter.ReplayAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.Equal(0, Directory.GetFiles(_queue, "*.json").Length);
    }

    /// <summary>Waits until the background drain performed the expected number of sends.</summary>
    private static async Task WaitForDeliveryAsync(List<string> deliveries, int expectedCount)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (deliveries.Count >= expectedCount) return;
            await Task.Delay(50);
        }
        Assert.True(false, $"Only {deliveries.Count} of {expectedCount} delivery attempt(s) happened.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_queue)) Directory.Delete(_queue, true);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly List<string> _deliveries;
        private HttpStatusCode _status;

        public StubHandler(List<string> deliveries, HttpStatusCode status)
        {
            _deliveries = deliveries;
            _status = status;
        }

        public void Simulate(HttpStatusCode status) => _status = status;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _deliveries.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(_status)
            {
                Content = new StringContent("{\"code\":200,\"body\":true}")
            };
        }
    }
}
