using System;
using System.IO;
using GeneralUpdate.Differential.Abstractions;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>Result of parsing a BSDIFF patch header: layout lengths, compression format, footer and seek convention.</summary>
    internal readonly struct PatchFormatInfo
    {
        /// <summary>Creates a fully populated header parse result.</summary>
        public PatchFormatInfo(
            long controlLength,
            long diffLength,
            long newSize,
            byte compressionFormat,
            int headerSize,
            PatchFooter? footer,
            bool seekBeforeRead)
        {
            ControlLength = controlLength;
            DiffLength = diffLength;
            NewSize = newSize;
            CompressionFormat = compressionFormat;
            HeaderSize = headerSize;
            Footer = footer;
            SeekBeforeRead = seekBeforeRead;
        }

        /// <summary>Length of the compressed control block.</summary>
        public long ControlLength { get; }

        /// <summary>Length of the compressed diff block.</summary>
        public long DiffLength { get; }

        /// <summary>Size of the file the patch produces.</summary>
        public long NewSize { get; }

        /// <summary>Bare compression format id (see <see cref="BsdiffFormat"/>); the footer flag is stripped.</summary>
        public byte CompressionFormat { get; }

        /// <summary>32 (legacy header) or 33 (extended header).</summary>
        public int HeaderSize { get; }

        /// <summary>The integrity footer when present; <c>null</c> for legacy patches.</summary>
        public PatchFooter? Footer { get; }

        /// <summary>
        /// Seek convention of the control tuples: <c>true</c> when <c>ctrl[2]</c> must be applied
        /// before this tuple's diff read (patches of this version), <c>false</c> when it is applied
        /// at the end of the tuple (every footer-less format released before 10.6.0).
        /// </summary>
        public bool SeekBeforeRead { get; }
    }

    /// <summary>
    /// Parses BSDIFF patch headers and resolves the matching <see cref="ICompressionProvider"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Format identification, in order of precedence:
    /// <list type="bullet">
    ///   <item><description>Header format byte with <see cref="PatchFooter.HeaderFlag"/> set (0x80-0x83):
    ///   a patch of this version. The integrity footer is mandatory — a missing or damaged trailer is a
    ///   <see cref="PatchFormatException"/>, never a downgrade to legacy semantics.</description></item>
    ///   <item><description>Bare format byte 0x00-0x02 without footer: a footer-less patch written by a
    ///   release before 10.6.0 (33-byte header).</description></item>
    ///   <item><description>Anything else: an upstream BSDIFF40 patch, i.e. a 32-byte header followed by
    ///   BZip2 data that necessarily starts with <c>'B'</c>.</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <see cref="Read"/> requires a readable seekable stream and always restores the stream position
    /// to its entry value.
    /// </para>
    /// </remarks>
    internal static class PatchFormatDetector
    {
        /// <summary>Parses the patch header from a stream positioned anywhere.</summary>
        /// <exception cref="PatchFormatException">
        /// Thrown when the patch is truncated or structurally invalid: bad magic, negative or
        /// out-of-range block lengths, an unrecognised format byte, or a footer that is mandatory but absent.
        /// </exception>
        internal static PatchFormatInfo Read(Stream patchStream)
        {
            if (!patchStream.CanRead)
                throw new ArgumentException("Patch stream must be readable.", nameof(patchStream));
            if (!patchStream.CanSeek)
                throw new ArgumentException("Patch stream must be seekable.", nameof(patchStream));

            long originalPosition = patchStream.Position;
            try
            {
                patchStream.Seek(0, SeekOrigin.Begin);

                byte[] header;
                try
                {
                    header = BsdiffFormat.ReadExactly(patchStream, BsdiffFormat.HeaderSize);
                }
                catch (EndOfStreamException ex)
                {
                    // A short header is a format failure like any other, so that callers which
                    // recover from PatchException (e.g. the full-file fallback) also recover from it.
                    throw new PatchFormatException(
                        $"Corrupt patch: the header is truncated ({patchStream.Length} of {BsdiffFormat.HeaderSize} bytes).", ex);
                }

                long signature = BsdiffFormat.ReadInt64(header, 0);
                if (signature != BsdiffFormat.FileSignature)
                    throw new PatchFormatException("Corrupt patch: invalid magic signature.");

                long controlLength = BsdiffFormat.ReadInt64(header, 8);
                long diffLength = BsdiffFormat.ReadInt64(header, 16);
                long newSize = BsdiffFormat.ReadInt64(header, 24);
                if (controlLength < 0 || diffLength < 0 || newSize < 0)
                    throw new PatchFormatException("Corrupt patch: negative length in header.");

                long streamLength = patchStream.Length;
                PatchFooter? footer = PatchFooter.TryRead(patchStream, out var parsed) ? parsed : null;
                // Everything after the header and before the trailer (when there is one).
                long bodyLength = footer != null ? streamLength - PatchFooter.Size : streamLength;

                bool hasFormatByte = streamLength > BsdiffFormat.HeaderSize;
                byte headerByte = hasFormatByte ? BsdiffFormat.ReadExactly(patchStream, 1)[0] : (byte)0;

                byte compressionFormat;
                int headerSize;
                bool seekBeforeRead;
                if ((headerByte & PatchFooter.HeaderFlag) != 0)
                {
                    compressionFormat = (byte)(headerByte & PatchFooter.CompressionFormatMask);
                    headerSize = BsdiffFormat.ExtendedHeaderSize;
                    seekBeforeRead = true;
                    if (footer == null)
                    {
                        throw new PatchFormatException(
                            $"Corrupt patch: the header (format byte 0x{headerByte:X2}) declares an integrity footer, " +
                            "but the trailer is missing or damaged. The patch is truncated or was altered; " +
                            "it must be re-downloaded or regenerated.");
                    }
                }
                else if (footer != null)
                {
                    // Without the header flag the seek convention of the control tuples is unknown,
                    // so applying would be a guess. Never guess with a file's contents.
                    throw new PatchFormatException(
                        $"Corrupt patch: an integrity footer is present but the header format byte 0x{headerByte:X2} " +
                        "does not announce one. Patches must be generated and applied with the same version of GeneralUpdate.Differential.");
                }
                else if (hasFormatByte && IsLegacyFormatVersion(headerByte))
                {
                    // Footer-less patch written by a release before 10.6.0 (33-byte header).
                    compressionFormat = headerByte;
                    headerSize = BsdiffFormat.ExtendedHeaderSize;
                    seekBeforeRead = false;
                }
                else if (hasFormatByte && headerByte == BsdiffFormat.LzmaFormatVersion)
                {
                    // LZMA is younger than the footer flag, so no released writer ever emitted it bare.
                    throw new PatchFormatException(
                        $"Corrupt patch: compression format 0x03 (LZMA) is only valid with an integrity footer " +
                        $"(header byte 0x{PatchFooter.EncodeHeaderByte(BsdiffFormat.LzmaFormatVersion):X2}); got 0x03.");
                }
                else if (!hasFormatByte || headerByte == Bzip2StreamFirstByte)
                {
                    // Upstream BSDIFF40: 32-byte header, the blocks start right away with BZip2 data.
                    compressionFormat = BsdiffFormat.BZip2FormatVersion;
                    headerSize = BsdiffFormat.HeaderSize;
                    seekBeforeRead = false;
                }
                else
                {
                    throw new PatchFormatException(
                        $"Corrupt patch: unrecognised header byte 0x{headerByte:X2} at offset {BsdiffFormat.HeaderSize} " +
                        $"(neither a compression format id nor the start of BZip2 data).");
                }

                // Resolve the provider here as well: an unsupported format is a format failure, not a
                // late surprise after the base file has already been hashed.
                ResolveProvider(compressionFormat);

                // The control and diff blocks must lie inside the body. Written as ordered
                // comparisons on non-negative values, so no sum can overflow.
                long available = bodyLength - headerSize;
                if (available < 0 || controlLength > available || diffLength > available - controlLength)
                {
                    throw new PatchFormatException(
                        $"Corrupt patch: truncated body — the header places the control and diff blocks beyond the end of " +
                        $"the patch ({headerSize} + {controlLength} + {diffLength} bytes needed, {Math.Max(available, 0)} available).");
                }

                return new PatchFormatInfo(controlLength, diffLength, newSize, compressionFormat, headerSize, footer, seekBeforeRead);
            }
            finally
            {
                patchStream.Position = originalPosition;
            }
        }

        /// <summary>
        /// Resolves the decompression provider for a patch's bare compression format id.
        /// </summary>
        /// <exception cref="PatchFormatException">
        /// Thrown when the format is unknown, or when it is Brotli on a netstandard2.0 build
        /// (no BCL BrotliStream available there).
        /// </exception>
        internal static ICompressionProvider ResolveProvider(byte compressionFormat)
        {
#if !NET6_0_OR_GREATER
            if (compressionFormat == BsdiffFormat.BrotliFormatVersion)
                throw new PatchFormatException(
                    "Patch compression format 0x02 (Brotli) requires a net8.0+ build of GeneralUpdate.Differential; " +
                    "the netstandard2.0 asset has no Brotli provider.");
#endif

            return compressionFormat switch
            {
                BsdiffFormat.BZip2FormatVersion => new BZip2CompressionProvider(),
                BsdiffFormat.DeflateFormatVersion => new DeflateCompressionProvider(),
#if NET6_0_OR_GREATER
                BsdiffFormat.BrotliFormatVersion => new BrotliCompressionProvider(),
#endif
                BsdiffFormat.LzmaFormatVersion => new LzmaCompressionProvider(),
                _ => throw new PatchFormatException(
                    $"Corrupt patch: unsupported compression format 0x{compressionFormat:X2}. " +
                    $"This build understands 0x00 (BZip2), 0x01 (Deflate), 0x03 (LZMA){FormatHints()}.")
            };

            static string FormatHints()
            {
#if NET6_0_OR_GREATER
                return ", 0x02 (Brotli)";
#else
                return ", 0x02 (Brotli, net8.0+ builds only)";
#endif
            }
        }

        private const byte Bzip2StreamFirstByte = (byte)'B';

        /// <summary>Format ids that released writers emitted without a footer flag.</summary>
        private static bool IsLegacyFormatVersion(byte candidate)
        {
            return candidate == BsdiffFormat.BZip2FormatVersion
                   || candidate == BsdiffFormat.DeflateFormatVersion
                   || candidate == BsdiffFormat.BrotliFormatVersion;
        }
    }
}
