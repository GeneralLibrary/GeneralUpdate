using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GeneralUpdate.Core.Download.Reporting;

/// <summary>
/// Exclusive queue lock shared by the file-based report outboxes. Backed by a lock file
/// opened with <c>FileShare.None</c>; contention is handled by polling until the timeout
/// elapses. The lock file itself carries no data — it is only the mutual-exclusion token.
/// </summary>
internal static class ReportQueueLock
{
    /// <summary>Acquires the queue lock, waiting up to <paramref name="timeout"/> under contention.</summary>
    /// <exception cref="IOException">Thrown when the lock is still held after the timeout.</exception>
    public static async Task<FileStream> AcquireAsync(string directory, string lockFileName,
        TimeSpan timeout, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var started = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(Path.Combine(directory, lockFileName), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (started.Elapsed < timeout)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
            }
        }
    }
}
