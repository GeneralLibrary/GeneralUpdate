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
    /// Reads a GUBUNDLE1 patch bundle produced by <see cref="BundleWriter"/>: validates the
    /// whole-package SHA256 footer and the entry table, then exposes entries for enumeration,
    /// seekable per-entry payload streams and verified extraction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bundle stream must be seekable and readable for the lifetime of the reader
    /// (file streams are the intended source). The footer is verified once in <see cref="Open"/> —
    /// a bundle failing that check refuses to open at all, before any entry is touched. A package
    /// hash proves the download is intact, not that its producer was careful, so the entry table is
    /// validated on top of it: entry paths must be safe relative paths and every payload range must
    /// lie inside the package.
    /// </para>
    /// <para>
    /// Entry streams are independent windows in the sense that each has its own position, but they
    /// share the bundle's underlying stream. Reads on different entries may run concurrently — the
    /// seek/read pair on the shared stream is synchronised — while a single entry stream is not
    /// safe for concurrent use.
    /// </para>
    /// </remarks>
    public sealed class BundleReader : IDisposable
    {
        private readonly Stream _stream;
        private readonly bool _ownsStream;
        private readonly object _ioGate = new object();
        private readonly List<BundleEntry> _entries = new List<BundleEntry>();

        private BundleReader(Stream stream, bool ownsStream)
        {
            _stream = stream;
            _ownsStream = ownsStream;
        }

        /// <summary>
        /// Opens and fully validates a bundle: header, entry table, payload ranges and whole-package SHA256.
        /// </summary>
        /// <param name="bundleStream">A readable, seekable stream over the bundle.</param>
        /// <param name="ownsStream">
        /// When <c>true</c>, the reader closes <paramref name="bundleStream"/> on <see cref="Dispose"/>,
        /// and also when validation fails so that a rejected bundle never keeps its file locked.
        /// </param>
        /// <exception cref="PatchFormatException">
        /// Thrown when the container is corrupt, truncated or describes entries that cannot be
        /// consumed safely (unsafe paths, out-of-range payload ranges, unknown flags).
        /// </exception>
        public static BundleReader Open(Stream bundleStream, bool ownsStream = false)
        {
            if (bundleStream == null) throw new ArgumentNullException(nameof(bundleStream));
            if (!bundleStream.CanRead || !bundleStream.CanSeek)
                throw new ArgumentException("The bundle stream must be readable and seekable.", nameof(bundleStream));

            long contentLength = bundleStream.Length - BundleFormat.FooterSize;
            if (contentLength < BundleFormat.HeaderSize)
                throw new PatchFormatException("Corrupt bundle: shorter than a header.");

            // Verify the whole-package footer first; refuse to expose anything on a bad package.
            bundleStream.Seek(0, SeekOrigin.Begin);
            using (var sha = SHA256.Create())
            {
                var buffer = new byte[1024 * 1024];
                long remaining = contentLength;
                while (remaining > 0)
                {
                    int read = bundleStream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                    if (read == 0)
                        throw new PatchFormatException("Corrupt bundle: unexpected end of package content.");
                    sha.TransformBlock(buffer, 0, read, null, 0);
                    remaining -= read;
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                BundleFormat.VerifyFooter(bundleStream, sha, contentLength);
            }

            var reader = new BundleReader(bundleStream, ownsStream);
            try
            {
                bundleStream.Seek(0, SeekOrigin.Begin);
                (_, int entryCount) = BundleFormat.ReadHeader(bundleStream);

                var table = new List<(string RelativePath, long Offset, long Length, byte[] PatchHash, byte[] TargetHash, byte Flags)>(entryCount);
                for (int i = 0; i < entryCount; i++)
                {
                    // Guarded per record: a count larger than the real table must fail as a corrupt
                    // package here, not as a low-level read error.
                    if (bundleStream.Position + BundleFormat.MinEntryRecordSize > contentLength)
                    {
                        throw new PatchFormatException(
                            $"Corrupt bundle: the entry table overruns the package (entry {i + 1} of {entryCount} starts at " +
                            $"offset {bundleStream.Position}, the content ends at {contentLength}).");
                    }

                    var record = BundleFormat.ReadEntry(bundleStream);
                    BundleFormat.ValidateEntry(record.RelativePath, record.Offset, record.Length, record.Flags);
                    table.Add(record);
                }

                // Entry offsets are relative to the payload area, which begins right after the entry
                // table. Expose entries with absolute bundle offsets.
                long dataStart = bundleStream.Position;
                long payloadLength = contentLength - dataStart;
                foreach (var record in table)
                {
                    // Ordered comparisons on non-negative values: no sum can overflow.
                    if (record.Length > payloadLength || record.Offset > payloadLength - record.Length)
                    {
                        throw new PatchFormatException(
                            $"Corrupt bundle: entry '{record.RelativePath}' (offset {record.Offset}, length {record.Length}) " +
                            $"lies outside the {payloadLength}-byte payload area.");
                    }

                    reader._entries.Add(new BundleEntry(reader, record.RelativePath, dataStart + record.Offset, record.Length,
                        record.PatchHash, record.TargetHash, (record.Flags & BundleFormat.EntryFlagRaw) != 0));
                }

                return reader;
            }
            catch (EndOfStreamException ex)
            {
                throw new PatchFormatException("Corrupt bundle: the entry table is truncated.", ex);
            }
            catch
            {
                // Nothing references the reader yet, so releasing it here cannot surprise anybody.
                reader.Dispose();
                throw;
            }
        }

        /// <summary>Opens a bundle from a file path (the reader owns the stream).</summary>
        /// <exception cref="PatchFormatException">Thrown when the container is corrupt or truncated.</exception>
        public static BundleReader OpenFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentNullException(nameof(path));
            return Open(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), ownsStream: true);
        }

        /// <summary>Gets the number of entries in the bundle.</summary>
        public int EntryCount => _entries.Count;

        /// <summary>Enumerates all entries, in container order.</summary>
        public IEnumerable<BundleEntry> Entries => _entries;

        /// <summary>
        /// Opens a read-only stream over one entry's payload bytes. The stream has its own position
        /// and disposing it does not close the bundle.
        /// </summary>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="entry"/> is not an entry of this reader.</exception>
        /// <exception cref="PatchFormatException">Thrown when <paramref name="entry"/> does not belong to this bundle or lies outside it.</exception>
        public Stream OpenEntryStream(BundleEntry entry)
        {
            // Only ranges recorded by this reader for this stream may be used: an entry handed over
            // from another bundle would address unrelated bytes of this one.
            if (!ReferenceEquals(entry.Reader, this))
            {
                throw new PatchFormatException(
                    $"Corrupt bundle: the entry '{entry.RelativePath}' does not belong to this bundle.");
            }

            return new PartialStream(_stream, entry.Offset, entry.Length, _ioGate);
        }

        /// <summary>
        /// Extracts every entry under <paramref name="rootDirectory"/>, verifying each payload
        /// against its SHA256 and overwriting existing files atomically (write to a temporary file
        /// in the destination directory, verify, then move into place).
        /// </summary>
        /// <param name="rootDirectory">Directory the entry paths are relative to. Created when missing.</param>
        /// <param name="cancellationToken">Checked before every entry and around every copy chunk.</param>
        /// <returns>A task that completes when every entry has been extracted and verified.</returns>
        /// <exception cref="PatchFormatException">
        /// Thrown when an entry path would escape <paramref name="rootDirectory"/> or a payload fails
        /// its SHA256 check. Entries extracted before the failing one remain on disk.
        /// </exception>
        /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
        public async Task ExtractToDirectoryAsync(string rootDirectory, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
                throw new ArgumentNullException(nameof(rootDirectory));

            // Canonical root with a trailing separator, so that the prefix test cannot be fooled by
            // a sibling directory sharing the root's name ("app" vs "app-extra").
            string root = Path.GetFullPath(rootDirectory);
            string rootPrefix =
                root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var comparison = PathComparison();

            Directory.CreateDirectory(root);
            foreach (var entry in _entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string destination = Path.GetFullPath(
                    Path.Combine(root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(rootPrefix, comparison))
                {
                    throw new PatchFormatException(
                        $"Corrupt bundle: entry '{entry.RelativePath}' resolves outside the extraction directory '{root}'.");
                }

                string directory = Path.GetDirectoryName(destination)!;
                Directory.CreateDirectory(directory);
                string temporary = Path.Combine(directory, Path.GetRandomFileName());
                try
                {
                    using (var input = OpenEntryStream(entry))
                    using (var sha = SHA256.Create())
                    using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        var buffer = new byte[1024 * 1024];
                        int read;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            sha.TransformBlock(buffer, 0, read, null, 0);
                            await output.WriteAsync(buffer, 0, read, cancellationToken).ConfigureAwait(false);
                        }
                        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                        if (!HashUtility.ToHex(sha.Hash!).Equals(entry.PatchSha256Hex, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new PatchFormatException(
                                $"Corrupt bundle: entry '{entry.RelativePath}' failed its SHA256 check; the payload is not what the entry table describes.");
                        }
                    }

                    // The verified copy replaces the loose file, if any, in one step.
                    if (File.Exists(destination))
                    {
                        File.SetAttributes(destination, FileAttributes.Normal);
                        File.Delete(destination);
                    }
                    File.Move(temporary, destination);
                }
                catch
                {
                    PatchIo.TryDeleteFile(temporary);
                    throw;
                }
            }
        }

        /// <summary>Closes the underlying bundle stream when owned.</summary>
        public void Dispose()
        {
            if (_ownsStream)
                _stream.Dispose();
        }

        /// <summary>
        /// Comparison for the extraction-root prefix test: Windows file systems do not distinguish
        /// case, everywhere else the canonical spelling of <see cref="Path.GetFullPath(string)"/> is exact.
        /// </summary>
        private static StringComparison PathComparison() =>
            Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
    }
}
