using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Formats;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Builds a GUBUNDLE1 patch bundle: a single-file container holding every per-file patch of an
    /// update (plus verbatim copies of new files), with per-entry and whole-package SHA256
    /// protection. <see cref="BundleReader"/> consumes the result.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Usage: <see cref="AddAsync"/> each payload (forward-only input streams are fine — payloads
    /// are staged into one delete-on-close scratch file), then <see cref="WriteTo"/> once.
    /// </para>
    /// <para>
    /// The bundle payload blocks are stored uncompressed: per-file patches are already compressed,
    /// so a second compression layer would only waste CPU.
    /// </para>
    /// </remarks>
    public sealed class BundleWriter : IDisposable
    {
        private sealed class PendingEntry
        {
            public string RelativePath = string.Empty;
            public long Offset;
            public long Length;
            public byte[] PatchHash = new byte[32];
            public byte[] TargetHash = new byte[32];
            public bool IsRaw;
        }

        private readonly Stream _scratch;
        private readonly bool _ownsScratch;
        private readonly List<PendingEntry> _entries = new List<PendingEntry>();
        private long _scratchLength;
        private bool _disposed;

        /// <summary>Creates a writer that stages payloads into its own delete-on-close scratch file.</summary>
        public BundleWriter()
            : this(CreateScratch(), ownsScratch: true)
        {
        }

        /// <summary>Creates a writer over a caller-provided staging stream (must be seekable/readable).</summary>
        public BundleWriter(Stream scratchStagingStream, bool ownsScratch = false)
        {
            _scratch = scratchStagingStream ?? throw new ArgumentNullException(nameof(scratchStagingStream));
            if (!_scratch.CanWrite || !_scratch.CanSeek || !_scratch.CanRead)
                throw new ArgumentException("The bundle staging stream must support read, write and seek.", nameof(scratchStagingStream));
            _ownsScratch = ownsScratch;
            _scratchLength = _scratch.Length;
        }

        /// <summary>Gets the number of entries added so far.</summary>
        public int EntryCount => _entries.Count;

        /// <summary>
        /// Stages a patch payload for the given application-relative path.
        /// The payload stream is consumed fully (forward-only inputs are fine).
        /// </summary>
        /// <param name="relativePath">
        /// Application-relative path with forward slashes (1..260 UTF-8 bytes). Must be a plain
        /// relative path: not rooted, no '.'/'..' segments, no ':' — the same rule the reader enforces.
        /// </param>
        /// <param name="payload">Patch bytes (or raw file bytes when <paramref name="isRaw"/>).</param>
        /// <param name="targetSha256">
        /// Expected SHA256 of the file after the payload is applied (lowercase hex, 64 chars);
        /// required for patches, ignored (zeroed) for raw entries.
        /// </param>
        /// <param name="isRaw">True when the payload is a verbatim new/unknown file copy.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        public async Task AddAsync(string relativePath, Stream payload, string? targetSha256 = null,
            bool isRaw = false, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            if (string.IsNullOrEmpty(relativePath))
                throw new ArgumentNullException(nameof(relativePath));
            if (payload == null)
                throw new ArgumentNullException(nameof(payload));
            // Fail on the producer side already: the reader rejects such paths, so a bundle carrying
            // one could never be applied.
            string? pathError = BundleFormat.GetRelativePathError(relativePath);
            if (pathError != null)
                throw new ArgumentException(
                    $"Invalid bundle relative path '{relativePath}': {pathError}", nameof(relativePath));
            if (!isRaw && !IsValidSha256Hex(targetSha256))
                throw new ArgumentException("A patch entry requires the 64-hex-char target SHA256.", nameof(targetSha256));
            var targetHashHex = targetSha256; // non-null when isRaw is false (validated above)

            byte[] patchHash;
            long written;
            try
            {
                using (var sha = SHA256.Create())
                {
                    _scratch.Seek(_scratchLength, SeekOrigin.Begin);
                    written = 0;
                    var buffer = new byte[1024 * 1024];
                    int read;
                    while ((read = await payload.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await _scratch.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                        sha.TransformBlock(buffer, 0, read, null, 0);
                        written += read;
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    patchHash = sha.Hash!;
                }

                var entry = new PendingEntry
                {
                    RelativePath = relativePath,
                    Offset = _scratchLength,
                    Length = written,
                    PatchHash = patchHash,
                    TargetHash = new byte[32],
                    IsRaw = isRaw
                };
                if (!isRaw)
                {
                    for (int i = 0; i < 32; i++)
                        entry.TargetHash[i] = Convert.ToByte(targetHashHex!.Substring(i * 2, 2), 16);
                }

                _scratchLength += written;
                _entries.Add(entry);
            }
            finally
            {
                payload.Dispose();
            }
        }

        /// <summary>
        /// Writes the container: header, entry table, concatenated payloads and the whole-package
        /// SHA256 footer. <paramref name="output"/> must be seekable (documented contract); the
        /// stream position is left just past the footer.
        /// </summary>
        public void WriteTo(Stream output)
        {
            ThrowIfDisposed();
            if (output == null) throw new ArgumentNullException(nameof(output));
            if (!output.CanSeek)
                throw new ArgumentException("Bundle output must be seekable.", nameof(output));

            using (var sha = SHA256.Create())
            {
                // Every byte written from here to the footer contributes to the package hash.
                var hashing = new HashingOutputStream(output, sha);
                BundleFormat.WriteHeader(hashing, flags: 0, entryCount: _entries.Count);
                foreach (var e in _entries)
                    BundleFormat.WriteEntry(hashing, e.RelativePath, e.Offset, e.Length, e.PatchHash, e.TargetHash,
                        e.IsRaw ? BundleFormat.EntryFlagRaw : (byte)0);

                _scratch.Seek(0, SeekOrigin.Begin);
                var buffer = new byte[1024 * 1024];
                long remaining = _scratchLength;
                while (remaining > 0)
                {
                    int read = _scratch.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read == 0)
                        throw new IOException("Bundle staging stream ended prematurely.");
                    hashing.Write(buffer, 0, read);
                    remaining -= read;
                }
                hashing.Flush();

                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                BundleFormat.WriteFooter(output, sha);
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_ownsScratch)
                _scratch.Dispose();
        }

        private static Stream CreateScratch()
        {
            var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            return new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                4096, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        }

        private static bool IsValidSha256Hex(string? hex)
        {
            if (hex == null || hex.Length != 64)
                return false;
            foreach (char c in hex)
            {
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                    return false;
            }
            return true;
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(BundleWriter));
        }

        /// <summary>Wraps an output stream, feeding every written byte into the package SHA256.</summary>
        private sealed class HashingOutputStream : Stream
        {
            private readonly Stream _inner;
            private readonly SHA256 _sha;

            public HashingOutputStream(Stream inner, SHA256 sha)
            {
                _inner = inner;
                _sha = sha;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() => _inner.Flush();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count)
            {
                _sha.TransformBlock(buffer, offset, count, null, 0);
                _inner.Write(buffer, offset, count);
            }
        }
    }
}
