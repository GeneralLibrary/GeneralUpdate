using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>
    /// Single source of truth for the GUBUNDLE1 multi-file patch container layout: magic,
    /// header/entry-table/footer encoding and hash helpers. The bundle facades
    /// (<see cref="GeneralUpdate.Differential.Bundle.BundleWriter"/> /
    /// <see cref="GeneralUpdate.Differential.Bundle.BundleReader"/>) never touch byte order.
    /// </summary>
    internal static class BundleFormat
    {
        internal const int HeaderSize = 16;
        internal const int FooterSize = 32;

        internal const byte FormatVersion = 0x01;

        /// <summary>Entry flag: the payload is a verbatim file copy (unknown/new file), not a patch.</summary>
        internal const byte EntryFlagRaw = 0x01;

        /// <summary>Maximum encoded relative-path length in bytes (matches MAX_PATH).</summary>
        internal const int MaxPathBytes = 260;

        private static readonly byte[] Magic =
        {
            (byte)'G', (byte)'U', (byte)'B', (byte)'N', (byte)'D', (byte)'L', (byte)'\x00', FormatVersionByte
        };

        private const byte FormatVersionByte = 0x01;

        /// <summary>Entry table record length for a given relative path (u16 prefix + path + fixed metadata).</summary>
        internal static int EntryLength(int pathByteCount) => 2 + pathByteCount + 8 + 8 + 32 + 32 + 1;

        /// <summary>Serialises the 16-byte header. Entry count is written lazily by the writer once known.</summary>
        internal static void WriteHeader(Stream output, ushort flags, int entryCount)
        {
            output.Write(Magic, 0, Magic.Length);
            WriteUInt16(output, (ushort)(FormatVersion << 8 | 0)); // version in high byte, reserved low
            WriteUInt16(output, flags);
            WriteUInt32(output, unchecked((uint)entryCount));
        }

        /// <summary>Writes one entry-table record.</summary>
        internal static void WriteEntry(Stream output, string relativePath, long offset, long length,
            byte[] patchHash, byte[] targetHash, byte flags)
        {
            byte[] path = Encoding.UTF8.GetBytes(relativePath);
            if (path.Length == 0 || path.Length > MaxPathBytes)
                throw new ArgumentException(
                    $"Bundle relative path must be 1..{MaxPathBytes} UTF-8 bytes: '{relativePath}'.", nameof(relativePath));

            WriteUInt16(output, (ushort)path.Length);
            output.Write(path, 0, path.Length);
            WriteInt64(output, offset);
            WriteInt64(output, length);
            output.Write(patchHash, 0, 32);
            output.Write(targetHash, 0, 32);
            output.WriteByte(flags);
        }

        /// <summary>Reads the 16-byte header, validating magic and version. Returns (flags, entryCount).</summary>
        internal static (ushort Flags, int EntryCount) ReadHeader(Stream stream)
        {
            byte[] header = BsdiffFormat.ReadExactly(stream, HeaderSize);
            for (int i = 0; i < Magic.Length; i++)
            {
                if (header[i] != Magic[i])
                    throw new PatchFormatException("Corrupt bundle: invalid magic signature.");
            }

            ushort versionField = ReadUInt16(header, 8);
            if ((versionField >> 8) != FormatVersion)
                throw new PatchFormatException(
                    $"Corrupt bundle: unsupported container version {versionField >> 8}.");
            ushort flags = ReadUInt16(header, 10);
            uint entryCount = ReadUInt32(header, 12);
            return (flags, unchecked((int)entryCount));
        }

        /// <summary>Reads one entry-table record at the current position.</summary>
        internal static (string RelativePath, long Offset, long Length, byte[] PatchHash, byte[] TargetHash, byte Flags)
            ReadEntry(Stream stream)
        {
            int pathLength = ReadUInt16(StreamReadBytes(stream, 2), 0);
            byte[] path = BsdiffFormat.ReadExactly(stream, pathLength);
            long offset = ReadInt64(StreamReadBytes(stream, 8), 0);
            long length = ReadInt64(StreamReadBytes(stream, 8), 0);
            byte[] patchHash = BsdiffFormat.ReadExactly(stream, 32);
            byte[] targetHash = BsdiffFormat.ReadExactly(stream, 32);
            int flagsByte = stream.ReadByte();
            if (flagsByte < 0)
                throw new PatchFormatException("Corrupt bundle: truncated entry flags.");
            return (Encoding.UTF8.GetString(path), offset, length, patchHash, targetHash, (byte)flagsByte);
        }

        /// <summary>Appends the SHA256 of everything written so far in <paramref name="hashState"/>.</summary>
        internal static void WriteFooter(Stream output, SHA256 hashState)
        {
            byte[] hash = hashState.Hash ?? throw new InvalidOperationException("Bundle hash state was not finalized.");
            output.Write(hash, 0, 32);
        }

        /// <summary>Reads and validates the 32-byte bundle footer against the streamed content hash.</summary>
        internal static void VerifyFooter(Stream stream, SHA256 hashState, long contentLength)
        {
            stream.Seek(contentLength, SeekOrigin.Begin);
            byte[] expected = BsdiffFormat.ReadExactly(stream, FooterSize);
            byte[] actual = hashState.Hash ?? throw new PatchFormatException("Corrupt bundle: hash state not finalized.");
            for (int i = 0; i < 32; i++)
            {
                if (expected[i] != actual[i])
                    throw new PatchFormatException(
                        $"Corrupt bundle: whole-package SHA256 mismatch (byte {i}). " +
                        $"The download is incomplete or was altered in transit.");
            }
        }

        // ---- little-endian primitives (single place for the container format) ----

        internal static void WriteUInt16(Stream output, ushort value)
        {
            output.WriteByte((byte)value);
            output.WriteByte((byte)(value >> 8));
        }

        internal static void WriteUInt32(Stream output, uint value)
        {
            for (int i = 0; i < 4; i++)
                output.WriteByte((byte)(value >> (8 * i)));
        }

        internal static void WriteInt64(Stream output, long value)
        {
            for (int i = 0; i < 8; i++)
                output.WriteByte((byte)((ulong)value >> (8 * i)));
        }

        internal static ushort ReadUInt16(byte[] buffer, int offset) =>
            (ushort)(buffer[offset] | (buffer[offset + 1] << 8));

        internal static uint ReadUInt32(byte[] buffer, int offset)
        {
            uint v = 0;
            for (int i = 0; i < 4; i++)
                v |= (uint)buffer[offset + i] << (8 * i);
            return v;
        }

        internal static long ReadInt64(byte[] buffer, int offset)
        {
            long v = 0;
            for (int i = 0; i < 8; i++)
                v |= (long)(ulong)buffer[offset + i] << (8 * i);
            return v;
        }

        private static byte[] StreamReadBytes(Stream stream, int count)
        {
            return BsdiffFormat.ReadExactly(stream, count);
        }
    }
}
