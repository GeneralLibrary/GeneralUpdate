using System;
using System.IO;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>
    /// Single source of truth for the on-disk BSDIFF patch format: magic, header layout,
    /// compression format version bytes, sign-magnitude integer encoding and exact stream reads.
    /// </summary>
    /// <remarks>
    /// Every byte written into or read from a patch file goes through this class. The differ
    /// classes contain algorithm logic only; this keeps the format contract in one place so the
    /// two differ implementations can never drift apart.
    /// </remarks>
    internal static class BsdiffFormat
    {
        /// <summary>BSDIFF 4.0 magic, read as a little-endian <see cref="long"/> ("BSDIFF40").</summary>
        internal const long FileSignature = 0x3034464649445342L;

        /// <summary>Legacy header size (magic + 3 lengths).</summary>
        internal const int HeaderSize = 32;

        /// <summary>Header size including the compression format version byte.</summary>
        internal const int ExtendedHeaderSize = 33;

        /// <summary>BZip2 compression (legacy default), also the legacy-header fallback.</summary>
        internal const byte BZip2FormatVersion = 0x00;

        /// <summary>Deflate compression (BCL, all target frameworks).</summary>
        internal const byte DeflateFormatVersion = 0x01;

        /// <summary>Brotli compression (BCL, net8.0+ builds only).</summary>
        internal const byte BrotliFormatVersion = 0x02;

        /// <summary>LZMA compression (vendored managed implementation, all target frameworks).</summary>
        internal const byte LzmaFormatVersion = 0x03;

        /// <summary>
        /// Writes a 64-bit signed integer in BSDIFF sign-magnitude encoding.
        /// Bytes 0-6: magnitude bits 0-55. Byte 7 lower 7 bits: magnitude bits 56-62.
        /// Byte 7 upper bit: sign flag (1 = negative).
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown for <see cref="long.MinValue"/>: sign-magnitude encoding cannot represent -2^63
        /// (it requires a 64th magnitude bit).
        /// </exception>
        internal static void WriteInt64(long value, byte[] buffer, int offset)
        {
            if (value == long.MinValue)
                throw new ArgumentOutOfRangeException(nameof(value),
                    $"{nameof(WriteInt64)} cannot encode long.MinValue ({long.MinValue}) in BSDIFF sign-magnitude format.");
            long magnitude = value < 0 ? -value : value;
            buffer[offset + 0] = (byte)(magnitude & 0xFF);
            buffer[offset + 1] = (byte)((magnitude >> 8) & 0xFF);
            buffer[offset + 2] = (byte)((magnitude >> 16) & 0xFF);
            buffer[offset + 3] = (byte)((magnitude >> 24) & 0xFF);
            buffer[offset + 4] = (byte)((magnitude >> 32) & 0xFF);
            buffer[offset + 5] = (byte)((magnitude >> 40) & 0xFF);
            buffer[offset + 6] = (byte)((magnitude >> 48) & 0xFF);
            buffer[offset + 7] = (byte)((magnitude >> 56) & 0x7F);
            if (value < 0)
                buffer[offset + 7] |= 0x80;
        }

        /// <summary>Reads a 64-bit signed integer in BSDIFF sign-magnitude encoding. Inverse of <see cref="WriteInt64"/>.</summary>
        internal static long ReadInt64(byte[] buffer, int offset)
        {
            long value =
                ((long)buffer[offset + 0]) |
                ((long)buffer[offset + 1] << 8) |
                ((long)buffer[offset + 2] << 16) |
                ((long)buffer[offset + 3] << 24) |
                ((long)buffer[offset + 4] << 32) |
                ((long)buffer[offset + 5] << 40) |
                ((long)buffer[offset + 6] << 48) |
                ((long)(buffer[offset + 7] & 0x7F) << 56);
            if ((buffer[offset + 7] & 0x80) != 0)
                value = -value;
            return value;
        }

        /// <summary>
        /// Reads exactly <paramref name="count"/> bytes from <paramref name="stream"/> into a freshly
        /// allocated array. Caller-owned; prefer the buffer overload on hot paths.
        /// </summary>
        /// <exception cref="EndOfStreamException">Thrown when the stream ends prematurely.</exception>
        internal static byte[] ReadExactly(Stream stream, int count)
        {
            byte[] data = new byte[count];
            ReadExactly(stream, data, 0, count);
            return data;
        }

        /// <summary>
        /// Reads exactly <paramref name="count"/> bytes into <paramref name="buffer"/> at <paramref name="offset"/>.
        /// </summary>
        /// <exception cref="EndOfStreamException">Thrown when the stream ends prematurely.</exception>
        internal static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int bytesRead = stream.Read(buffer, offset, count);
                if (bytesRead == 0)
                    throw new EndOfStreamException("Unexpected end of stream.");
                offset += bytesRead;
                count -= bytesRead;
            }
        }

        /// <summary>
        /// Asynchronously reads exactly <paramref name="count"/> bytes into
        /// <paramref name="buffer"/> at <paramref name="offset"/>, observing
        /// <paramref name="cancellationToken"/> on every read.
        /// </summary>
        /// <exception cref="EndOfStreamException">Thrown when the stream ends prematurely.</exception>
        internal static async System.Threading.Tasks.Task ReadExactlyAsync(Stream stream, byte[] buffer, int offset, int count,
            System.Threading.CancellationToken cancellationToken)
        {
            while (count > 0)
            {
                int bytesRead = await stream.ReadAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0)
                    throw new EndOfStreamException("Unexpected end of stream.");
                offset += bytesRead;
                count -= bytesRead;
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }
}
