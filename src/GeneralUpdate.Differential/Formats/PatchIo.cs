using System;
using System.IO;
using System.Threading;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>
    /// Stream plumbing shared by the differ implementations: cancellation-aware copies and the
    /// classification of exceptions raised while a patch is being decoded.
    /// </summary>
    internal static class PatchIo
    {
        private const int CopyBufferSize = 1024 * 1024;

        /// <summary>
        /// Copies <paramref name="source"/> to <paramref name="destination" /> in bounded chunks,
        /// observing <paramref name="cancellationToken"/> before every chunk. Unlike
        /// <see cref="Stream.CopyTo(Stream, int)"/> it therefore stops promptly when the operation is
        /// cancelled, instead of finishing a possibly multi-gigabyte compression first.
        /// </summary>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
        internal static void CopyWithCancellation(Stream source, Stream destination, CancellationToken cancellationToken)
        {
            var buffer = new byte[CopyBufferSize];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, read);
            }
        }

        /// <summary>
        /// Tells whether an exception raised while applying a patch was caused by the patch bytes
        /// (malformed, truncated, unsupported) rather than by the environment.
        /// </summary>
        /// <remarks>
        /// Decoders report damage in their own vocabulary — <c>EndOfStreamException</c> from short
        /// blocks, <c>InvalidDataException</c> from Deflate/Brotli, <c>DataErrorException</c> from
        /// LZMA, a bare <c>Exception</c> from the vendored BZip2 reader — and none of those is a
        /// <see cref="PatchException"/>, so a caller recovering from patch failures (the full-file
        /// fallback) would never see them. Everything thrown inside the decode loop is therefore
        /// treated as a format failure except for the failures that cannot be caused by the patch:
        /// cancellation, an earlier patch diagnosis, the file system (any <see cref="IOException"/>
        /// other than <c>EndOfStreamException</c>, which only reads of the patch raise, because
        /// reads of the base file are clamped to its length), access rights, and programming errors
        /// (disposed streams, invalid arguments, unsupported stream operations, out of memory).
        /// </remarks>
        internal static bool IsPatchContentFailure(Exception exception)
        {
            return !(exception is PatchException)
                   && !(exception is OperationCanceledException)
                   && !(exception is IOException && !(exception is EndOfStreamException))
                   && !(exception is UnauthorizedAccessException)
                   && !(exception is ObjectDisposedException)
                   && !(exception is ArgumentException)
                   && !(exception is NotSupportedException)
                   && !(exception is OutOfMemoryException);
        }

        /// <summary>Deletes a partially written output after a patch failure. Best-effort: never throws.</summary>
        internal static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // The original failure is the one worth reporting; a leftover temp file is harmless.
            }
        }
    }
}
