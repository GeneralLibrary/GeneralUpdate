using System;
using System.Threading;
using System.Threading.Tasks;

namespace GeneralUpdate.Core.Download.Reporting;

/// <summary>
/// Write-ahead update reporter: every report is first persisted into a per-installation
/// queue directory and only then handed to <see cref="HttpUpdateReporter"/> in the background.
/// A failed or offline send stays in the queue and is replayed on the next startup or check
/// cycle, so a transient network problem never loses an update outcome.
/// </summary>
/// <remarks>
/// The queue directory must be private to one installation (use
/// <see cref="GeneralUpdate.Core.FileSystem.UpdateStateDirectory.ReportsDirectory"/>).
/// Background replays are single-flight; reports enqueued during a drain are picked up by
/// the next replay instead of racing on the same queue files.
/// </remarks>
public sealed class OutboxUpdateReporter : IUpdateReporter, IDisposable
{
    private readonly PersistentUpdateReporter _outbox;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _draining;
    private bool _disposed;

    /// <summary>Creates a write-ahead reporter over <paramref name="queueDirectory"/>.</summary>
    /// <param name="queueDirectory">Private per-installation queue directory.</param>
    /// <param name="sender">The reporter that actually sends persisted reports.</param>
    /// <param name="lockTimeout">Maximum wait for the queue file lock during enqueue and replay.</param>
    public OutboxUpdateReporter(string queueDirectory, HttpUpdateReporter sender, TimeSpan? lockTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(queueDirectory))
            throw new ArgumentException("A queue directory is required.", nameof(queueDirectory));
        _outbox = new PersistentUpdateReporter(queueDirectory, sender, lockTimeout);
    }

    /// <summary>
    /// Persists the report, then starts a background replay. Delivery is at-least-once;
    /// a send failure keeps the report queued for the next replay.
    /// </summary>
    public async Task ReportAsync(UpdateReport report, CancellationToken token = default)
    {
        await _outbox.EnqueueAsync(report, token).ConfigureAwait(false);
        TryStartBackgroundDrain();
    }

    /// <summary>Replays queued reports inline. Used at startup and before each check cycle.</summary>
    public Task ReplayAsync(CancellationToken token = default) => _outbox.ReplayAsync(token);

    /// <summary>Cancels a running background replay so a disposing process is not held up by network I/O.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _disposeCts.Cancel();
        _disposeCts.Dispose();
    }

    private void TryStartBackgroundDrain()
    {
        // Single flight: one background drain at a time. Reports enqueued while a drain
        // runs are drained by the next ReportAsync / ReplayAsync call.
        if (_disposed || Interlocked.CompareExchange(ref _draining, 1, 0) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await _outbox.ReplayAsync(_disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_disposed)
            {
                // Disposal cancelled the drain; queued reports replay on the next run.
            }
            catch (Exception ex)
            {
                GeneralTracer.Warn($"OutboxUpdateReporter: background replay failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _draining, 0);
            }
        });
    }
}
