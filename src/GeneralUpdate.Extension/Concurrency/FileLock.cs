using System;
using System.IO;
using System.Threading;

namespace GeneralUpdate.Extension.Concurrency;

/// <summary>
/// Cross-process mutual exclusion backed by an exclusively-opened lock file.
/// Used to serialize catalog reads/writes when multiple processes share one
/// extensions directory (the in-process <see langword="lock"/> only guards threads).
/// The lock self-heals: if the owning process dies, the OS releases the handle and the
/// next acquirer succeeds — there are no stale locks to clean up.
/// </summary>
/// <remarks>
/// The lock file is never deleted. Mutual exclusion is tied to the open handle, not to the
/// pathname: once the handle is closed, another process can open the file, and deleting the
/// pathname afterwards would let a third process create a new file under the same name and
/// lock it while the second process still holds the old one. A leftover zero-byte file is
/// harmless — the next acquirer opens it.
/// </remarks>
internal sealed class FileLock : IDisposable
{
    private readonly FileStream? _stream;

    private FileLock(FileStream stream)
    {
        _stream = stream;
    }

    /// <summary>
    /// Tries to acquire the lock at <paramref name="lockPath"/>, polling until
    /// <paramref name="timeout"/> elapses.
    /// </summary>
    /// <exception cref="InvalidOperationException">The lock could not be acquired in time.</exception>
    public static FileLock Acquire(string lockPath, TimeSpan timeout)
    {
        var parentDir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var deadline = DateTime.UtcNow + timeout;
        var delayMs = 10;

        while (true)
        {
            FileStream? stream = null;
            try
            {
                // FileShare.None — the open fails with IOException while another process holds it.
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
                return new FileLock(stream);
            }
            catch (IOException)
            {
                stream?.Dispose();
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new InvalidOperationException(
                    $"Could not acquire the catalog lock '{lockPath}' within {timeout.TotalSeconds:0.#}s. " +
                    "Another process is operating on the same extensions directory.");
            }

            Thread.Sleep(delayMs);
            delayMs = Math.Min(delayMs * 2, 100);
        }
    }

    /// <summary>
    /// Releases the lock by closing the handle. The lock file stays where it is.
    /// </summary>
    public void Dispose()
    {
        _stream?.Dispose();
    }
}
