using System.Collections.Concurrent;
using GeneralUpdate.Extension.Common.Enums;
using GeneralUpdate.Extension.Core;
using GeneralUpdate.Extension.Catalog;
using GeneralUpdate.Extension.Download;
using GeneralUpdate.Extension.Compatibility;
using GeneralUpdate.Extension.Dependencies;
using GeneralUpdate.Extension.Communication;
using GeneralUpdate.Extension.Common.Models;
using GeneralUpdate.Extension;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.IO;

namespace GeneralUpdate.Extension.Download;

/// <summary>
/// Download queue manager for extensions
/// </summary>
public class DownloadQueueManager : IDownloadQueueManager
{
    private readonly ConcurrentQueue<DownloadTask> _downloadQueue = new();
    private readonly ConcurrentDictionary<string, DownloadTask> _activeTasks = new();
    private readonly SemaphoreSlim _semaphore;
    private readonly int _maxConcurrentDownloads;
    private readonly TimeSpan _completedTaskRetention;
    private readonly int _maxDownloadAttempts;
    private readonly TimeSpan _retryDelay;
    private readonly CancellationTokenSource _disposalCts = new();
    private readonly object _processingGate = new();
    private bool _isProcessing;
    private bool _disposed;

    /// <summary>Default retention period for completed tasks before they are removed from tracking.</summary>
    public static readonly TimeSpan DefaultCompletedTaskRetention = TimeSpan.FromMinutes(5);

    /// <summary>Default delay before a retry attempt (doubles per attempt, capped at 30s).</summary>
    public static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromSeconds(2);

    /// <inheritdoc/>
    public event EventHandler<DownloadTaskEventArgs>? DownloadStatusChanged;

    /// <inheritdoc/>
    public Func<string, string, IProgress<int>, CancellationToken, Task<bool>>? DownloadHandler { get; set; }

    /// <summary>
    /// Initialize download queue manager
    /// </summary>
    /// <param name="maxConcurrentDownloads">Maximum concurrent downloads</param>
    /// <param name="completedTaskRetention">
    /// How long completed tasks stay queryable via <see cref="GetTask"/> before automatic removal.
    /// Pass <see cref="TimeSpan.Zero"/> to remove immediately on completion.
    /// </param>
    /// <param name="maxDownloadAttempts">
    /// Total attempts per download before the task is marked failed. A retry resumes from the
    /// partially downloaded file (HTTP Range), so it only re-fetches the missing bytes.
    /// Default: 1 (no retry).
    /// </param>
    /// <param name="retryDelay">Base delay before retrying; doubles per attempt (capped at 30s).</param>
    public DownloadQueueManager(
        int maxConcurrentDownloads = 3,
        TimeSpan? completedTaskRetention = null,
        int maxDownloadAttempts = 1,
        TimeSpan? retryDelay = null)
    {
        _maxConcurrentDownloads = maxConcurrentDownloads;
        _completedTaskRetention = completedTaskRetention ?? DefaultCompletedTaskRetention;
        _maxDownloadAttempts = Math.Max(1, maxDownloadAttempts);
        _retryDelay = retryDelay ?? DefaultRetryDelay;
        _semaphore = new SemaphoreSlim(maxConcurrentDownloads, maxConcurrentDownloads);
        GeneralTracer.Info($"DownloadQueueManager: initialized. MaxConcurrentDownloads={maxConcurrentDownloads}, CompletedTaskRetention={_completedTaskRetention}, MaxDownloadAttempts={_maxDownloadAttempts}");
    }

    /// <inheritdoc/>
    public void Enqueue(DownloadTask task)
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(DownloadQueueManager));
        }

        GeneralTracer.Info($"DownloadQueueManager.Enqueue: queuing extension download. ExtensionId={task.Extension.Id}, Name={task.Extension.Name}");

        // Reject duplicate concurrent downloads for the same extension. Awaiting callers of the
        // in-flight task should instead await that task's completion.
        if (!_activeTasks.TryAdd(task.Extension.Id, task))
        {
            var existing = _activeTasks[task.Extension.Id];
            if (existing.Status == ExtensionUpdateStatus.UpdateSuccessful ||
                existing.Status == ExtensionUpdateStatus.UpdateFailed)
            {
                // Stale finished task still within its retention window — replace it.
                _activeTasks[task.Extension.Id] = task;
            }
            else
            {
                GeneralTracer.Warn($"DownloadQueueManager.Enqueue: duplicate download rejected. ExtensionId={task.Extension.Id}");
                throw new InvalidOperationException($"A download for extension '{task.Extension.Id}' is already in progress.");
            }
        }

        task.Status = ExtensionUpdateStatus.Queued;
        _downloadQueue.Enqueue(task);

        OnDownloadStatusChanged(task);

        TryStartProcessing();
    }

    /// <summary>
    /// Starts the processing loop unless another thread already started it.
    /// Uses a gate + queue-empty recheck so an enqueue racing with loop exit cannot strand a task.
    /// </summary>
    private void TryStartProcessing()
    {
        lock (_processingGate)
        {
            if (_isProcessing) return;
            _isProcessing = true;
        }

        _ = ProcessQueueAsync();
    }

    /// <inheritdoc/>
    public DownloadTask? GetTask(string extensionId)
    {
        return _activeTasks.TryGetValue(extensionId, out var task) ? task : null;
    }

    /// <inheritdoc/>
    public void CancelTask(string extensionId)
    {
        GeneralTracer.Info($"DownloadQueueManager.CancelTask: cancelling download. ExtensionId={extensionId}");
        if (_activeTasks.TryGetValue(extensionId, out var task))
        {
            task.CancellationTokenSource.Cancel();
            GeneralTracer.Info($"DownloadQueueManager.CancelTask: cancellation requested. ExtensionId={extensionId}");
        }
        else
        {
            GeneralTracer.Warn($"DownloadQueueManager.CancelTask: task not found in active tasks. ExtensionId={extensionId}");
        }
    }

    /// <inheritdoc/>
    public void RemoveTask(string extensionId)
    {
        _activeTasks.TryRemove(extensionId, out _);
    }

    /// <inheritdoc/>
    public List<DownloadTask> GetActiveTasks()
    {
        return _activeTasks.Values.ToList();
    }

    private async Task ProcessQueueAsync()
    {
        GeneralTracer.Info("DownloadQueueManager.ProcessQueueAsync: processing download queue.");

        try
        {
            while (true)
            {
                if (!_downloadQueue.TryDequeue(out var task))
                {
                    // Close the gate, then re-check the queue: an Enqueue between the failed
                    // dequeue and the flag reset may have arrived and would otherwise be stranded.
                    lock (_processingGate)
                    {
                        if (_downloadQueue.IsEmpty)
                        {
                            _isProcessing = false;
                            GeneralTracer.Info("DownloadQueueManager.ProcessQueueAsync: queue is empty, stopping processing.");
                            return;
                        }
                    }
                }

                if (task != null)
                {
                    GeneralTracer.Debug($"DownloadQueueManager.ProcessQueueAsync: dequeued task for ExtensionId={task.Extension.Id}, waiting for semaphore slot.");
                    try
                    {
                        await _semaphore.WaitAsync(_disposalCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Disposal while queued — surface cancellation to awaiters.
                        task.Status = ExtensionUpdateStatus.UpdateFailed;
                        task.ErrorMessage = "Download cancelled (queue disposed).";
                        OnDownloadStatusChanged(task);
                        task.Completion.TrySetResult(false);
                        continue;
                    }
                    _ = ProcessTaskAsync(task);
                }
            }
        }
        catch (Exception ex)
        {
            // Fire-and-forget task — without this catch a loop failure (e.g. a disposed
            // semaphore during shutdown) would vanish into an unobserved task and the
            // queue would silently stop processing.
            GeneralTracer.Error("DownloadQueueManager.ProcessQueueAsync: queue processing stopped by an unexpected error.", ex);
            lock (_processingGate)
            {
                _isProcessing = false;
            }
            // Restart processing if tasks arrived while the loop was dying.
            TryStartProcessing();
        }
    }

    private async Task ProcessTaskAsync(DownloadTask task)
    {
        GeneralTracer.Info($"DownloadQueueManager.ProcessTaskAsync: starting download task. ExtensionId={task.Extension.Id}, Name={task.Extension.Name}");
        try
        {
            task.Status = ExtensionUpdateStatus.Updating;
            task.Progress = 0;
            OnDownloadStatusChanged(task);

            if (DownloadHandler != null)
            {
                var progress = new Progress<int>(p =>
                {
                    task.Progress = p;
                    OnDownloadStatusChanged(task);
                });

                // Retry loop: transient network/server failures get another chance; each retry
                // resumes from the partial file, so only the missing bytes are re-fetched.
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        var success = await DownloadHandler(
                            task.Extension.Id,
                            task.SavePath,
                            progress,
                            task.CancellationTokenSource.Token);

                        if (!success)
                        {
                            throw new InvalidOperationException($"Download failed for extension {task.Extension.Id}");
                        }

                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        if (attempt >= _maxDownloadAttempts)
                        {
                            throw;
                        }

                        var delay = TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * (long)Math.Pow(2, attempt - 1), TimeSpan.FromSeconds(30).Ticks));
                        GeneralTracer.Warn($"DownloadQueueManager.ProcessTaskAsync: attempt {attempt}/{_maxDownloadAttempts} failed ({ex.Message}); retrying in {delay.TotalSeconds:0.#}s. ExtensionId={task.Extension.Id}");
                        await Task.Delay(delay, task.CancellationTokenSource.Token);
                    }
                }
            }
            else
            {
                // Fallback placeholder — no download handler configured
                await Task.Delay(100, task.CancellationTokenSource.Token);
            }

            task.Status = ExtensionUpdateStatus.UpdateSuccessful;
            task.Progress = 100;
            OnDownloadStatusChanged(task);
            task.Completion.TrySetResult(true);
            GeneralTracer.Info($"DownloadQueueManager.ProcessTaskAsync: download completed. ExtensionId={task.Extension.Id}");
        }
        catch (OperationCanceledException)
        {
            task.Status = ExtensionUpdateStatus.UpdateFailed;
            task.ErrorMessage = "Download cancelled";
            OnDownloadStatusChanged(task);
            task.Completion.TrySetResult(false);
            GeneralTracer.Warn($"DownloadQueueManager.ProcessTaskAsync: download cancelled. ExtensionId={task.Extension.Id}");
        }
        catch (Exception ex)
        {
            task.Status = ExtensionUpdateStatus.UpdateFailed;
            task.ErrorMessage = ex.Message;
            OnDownloadStatusChanged(task);
            task.Completion.TrySetResult(false);
            GeneralTracer.Error($"DownloadQueueManager.ProcessTaskAsync: download failed. ExtensionId={task.Extension.Id}", ex);
        }
        finally
        {
            try { _semaphore.Release(); }
            catch (ObjectDisposedException)
            {
                // Dispose() raced with the in-flight task — nothing left to release.
            }

            if (_completedTaskRetention <= TimeSpan.Zero)
            {
                _activeTasks.TryRemove(task.Extension.Id, out _);
            }
            else
            {
                // Schedule cleanup after the configured retention so status can still be polled.
                // The disposal token cancels pending cleanups on Dispose.
                var retention = _completedTaskRetention;
                _ = Task.Delay(retention, _disposalCts.Token)
                    .ContinueWith(t =>
                    {
                        if (!t.IsCanceled)
                        {
                            _activeTasks.TryRemove(task.Extension.Id, out var _);
                            GeneralTracer.Debug($"DownloadQueueManager: cleaned up completed task. ExtensionId={task.Extension.Id}");
                        }
                    }, TaskScheduler.Default);
            }
        }
    }

    private void OnDownloadStatusChanged(DownloadTask task)
    {
        GeneralTracer.Debug($"DownloadQueueManager.OnDownloadStatusChanged: ExtensionId={task.Extension.Id}, Status={task.Status}, Progress={task.Progress}");
        try
        {
            DownloadStatusChanged?.Invoke(this, new DownloadTaskEventArgs { Task = task });
        }
        catch (Exception ex)
        {
            // A misbehaving subscriber must not turn a successful download into a failed
            // one, nor escape into an unobserved task from a failure path.
            GeneralTracer.Warn($"DownloadQueueManager: DownloadStatusChanged subscriber threw. ExtensionId={task.Extension.Id}. {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
            return;

        GeneralTracer.Info($"DownloadQueueManager.Dispose: disposing. ActiveTasks={_activeTasks.Count}, QueuedTasks={_downloadQueue.Count}");
        _disposed = true;

        // Cancel all pending cleanup tasks
        _disposalCts.Cancel();

        // Fail any task still queued so awaiters of DownloadTask.Completion do not hang.
        while (_downloadQueue.TryDequeue(out var queuedTask))
        {
            queuedTask.Status = ExtensionUpdateStatus.UpdateFailed;
            queuedTask.ErrorMessage = "Download cancelled (queue disposed).";
            queuedTask.Completion.TrySetResult(false);
        }

        // Cancel all active download tasks
        foreach (var task in _activeTasks.Values)
        {
            task.CancellationTokenSource.Cancel();
        }
        _activeTasks.Clear();

        _semaphore.Dispose();
        _disposalCts.Dispose();
        GeneralTracer.Info("DownloadQueueManager.Dispose: all resources released.");
    }
}
