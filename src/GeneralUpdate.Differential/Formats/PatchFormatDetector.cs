using System;
using System.IO;
using GeneralUpdate.Differential.Abstractions;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>Result of parsing a BSDIFF patch header: layout lengths, compression format and footer.</summary>
    internal readonly struct PatchFormatInfo
    {
        /// <summary>Creates a fully populated header parse result.</summary>
        public PatchFormatInfo(
            long controlLength,
            long diffLength,
            long newSize,
            byte compressionFormat,
            int headerSize,
            PatchFooter? footer)
        {
            ControlLength = controlLength;
            DiffLength = diffLength;
            NewSize = newSize;
            CompressionFormat = compressionFormat;
            HeaderSize = headerSize;
            Footer = footer;
        }

        /// <summary>Length of the compressed control block.</summary>
        public long ControlLength { get; }

        /// <summary>Length of the compressed diff block.</summary>
        public long DiffLength { get; }

        /// <summary>Size of the file the patch produces.</summary>
        public long NewSize { get; }

        /// <summary>Compression format version byte (see <see cref="BsdiffFormat"/>).</summary>
        public byte CompressionFormat { get; }

        /// <summary>32 (legacy header) or 33 (extended header).</summary>
        public int HeaderSize { get; }

        /// <summary>The integrity footer when present; <c>null</c> for legacy patches.</summary>
        public PatchFooter? Footer { get; }
    }

    /// <summary>
    /// Parses BSDIFF patch headers and resolves the matching <see cref="ICompressionProvider"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Format identification: patches carrying a <see cref="PatchFooter"/> are anchored by its magic —
    /// the byte at offset 32 is always interpreted as the compression format version. Legacy
    /// (footer-less) patches fall back to the historical heuristic of peeking that byte; a byte that
    /// is not a known format version means the patch uses a 32-byte header with BZip2 data.
    /// </para>
    /// <para>
    /// <see cref="Read"/> requires a readable seekable stream and always restores the stream position
    /// to its entry value.
    /// </para>
    /// </remarks>
    internal static class PatchFormatDetector
    {
        /// <summary>Parses the patch header from a stream positioned anywhere.</summary>
        /// <exception cref="PatchFormatException">Thrown for invalid magic or negative block lengths.</exception>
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

                byte[] header = BsdiffFormat.ReadExactly(patchStream, BsdiffFormat.HeaderSize);

                long signature = BsdiffFormat.ReadInt64(header, 0);
                if (signature != BsdiffFormat.FileSignature)
                    throw new PatchFormatException("Corrupt patch: invalid magic signature.");

                long controlLength = BsdiffFormat.ReadInt64(header, 8);
                long diffLength = BsdiffFormat.ReadInt64(header, 16);
                long newSize = BsdiffFormat.ReadInt64(header, 24);
                if (controlLength < 0 || diffLength < 0 || newSize < 0)
                    throw new PatchFormatException("Corrupt patch: negative length in header.");

                PatchFooter? footer = PatchFooter.TryRead(patchStream, out var parsed) ? parsed : null;

                byte compressionFormat;
                int headerSize;
                if (footer != null)
                {
                    // Footer magic anchors the format: peek the byte at offset 32 (the 32-byte
                    // header buffer itself ends at index 31).
                    compressionFormat = BsdiffFormat.ReadExactly(patchStream, 1)[0];
                    headerSize = BsdiffFormat.ExtendedHeaderSize;
                }
                else if (patchStream.Length > BsdiffFormat.HeaderSize)
                {
                    // Legacy heuristic: peek byte 32; a known format version means an extended header,
                    // anything else is the first byte of compressed BZip2 data.
                    byte candidate = BsdiffFormat.ReadExactly(patchStream, 1)[0];
                    if (IsKnownFormatVersion(candidate))
                    {
                        compressionFormat = candidate;
                        headerSize = BsdiffFormat.ExtendedHeaderSize;
                    }
                    else
                    {
                        compressionFormat = BsdiffFormat.BZip2FormatVersion;
                        headerSize = BsdiffFormat.HeaderSize;
                    }
                }
                else
                {
                    // File ends exactly at 32 bytes (degenerate case).
                    compressionFormat = BsdiffFormat.BZip2FormatVersion;
                    headerSize = BsdiffFormat.HeaderSize;
                }

                return new PatchFormatInfo(controlLength, diffLength, newSize, compressionFormat, headerSize, footer);
            }
            finally
            {
                patchStream.Position = originalPosition;
            }
        }

        /// <summary>
        /// Resolves the decompression provider for a patch's compression format byte.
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
                    $"Corrupt patch: unsupported compression format version 0x{compressionFormat:X2}. " +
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

        private static bool IsKnownFormatVersion(byte candidate)
        {
            // Only formats ResolveProvider can actually handle.
            return candidate == BsdiffFormat.BZip2FormatVersion
                   || candidate == BsdiffFormat.DeflateFormatVersion
                   || candidate == BsdiffFormat.BrotliFormatVersion
                   || candidate == BsdiffFormat.LzmaFormatVersion;
        }
    }
}
