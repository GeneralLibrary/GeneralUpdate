using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using GeneralUpdate.Differential.Formats;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Reads a GUBUNDLE1 patch bundle produced by <see cref="BundleWriter"/>: validates the
    /// whole-package SHA256 footer, then exposes entries for enumeration and seekable
    /// per-entry payload streams.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bundle stream must be seekable and readable for the lifetime of the reader
    /// (file streams are the intended source). The footer is verified once in the constructor —
    /// a bundle failing that check refuses to open at all, before any entry is touched.
    /// </para>
    /// </remarks>
    public sealed class BundleReader : IDisposable
    {
        private readonly Stream _stream;
        private readonly bool _ownsStream;
        private readonly List<BundleEntry> _entries = new List<BundleEntry>();

        private BundleReader(Stream stream, bool ownsStream)
        {
            _stream = stream;
            _ownsStream = ownsStream;
        }

        /// <summary>
        /// Opens and fully validates a bundle: header, entry table and whole-package SHA256.
        /// </summary>
        /// <exception cref="PatchFormatException">Thrown when the container is corrupt or truncated.</exception>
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
            bundleStream.Seek(0, SeekOrigin.Begin);
            (_, int entryCount) = BundleFormat.ReadHeader(bundleStream);
            for (int i = 0; i < entryCount; i++)
            {
                var (relativePath, offset, length, patchHash, targetHash, flags) = BundleFormat.ReadEntry(bundleStream);
                bool isRaw = (flags & BundleFormat.EntryFlagRaw) != 0;
                reader._entries.Add(new BundleEntry(relativePath, offset, length, patchHash, targetHash, isRaw));
            }

            // Entry offsets are staging-relative; the payload area begins right after the entry
            // table. Expose entries with absolute bundle offsets.
            long dataStart = bundleStream.Position;
            for (int i = 0; i < reader._entries.Count; i++)
            {
                var e = reader._entries[i];
                reader._entries[i] = new BundleEntry(e.RelativePath, dataStart + e.Offset, e.Length,
                    HashFromHex(e.PatchSha256Hex), HashFromHex(e.TargetSha256Hex), e.IsRaw);
            }
            return reader;
        }

        /// <summary>Opens a bundle from a file path (the reader owns the stream).</summary>
        public static BundleReader OpenFile(string path)
        {
            return Open(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), ownsStream: true);
        }

        /// <summary>Gets the number of entries in the bundle.</summary>
        public int EntryCount => _entries.Count;

        /// <summary>Enumerates all entries, in container order.</summary>
        public IEnumerable<BundleEntry> Entries => _entries;

        /// <summary>
        /// Opens a read-only stream over one entry's payload bytes (an independent window on the
        /// bundle stream; disposing it does not close the bundle).
        /// </summary>
        public Stream OpenEntryStream(BundleEntry entry)
        {
            return new PartialStream(_stream, entry.Offset, entry.Length);
        }

        /// <summary>Closes the underlying bundle stream when owned.</summary>
        public void Dispose()
        {
            if (_ownsStream)
                _stream.Dispose();
        }

        private static byte[] HashFromHex(string hex)
        {
            var bytes = new byte[32];
            for (int i = 0; i < 32; i++)
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return bytes;
        }
    }
}
