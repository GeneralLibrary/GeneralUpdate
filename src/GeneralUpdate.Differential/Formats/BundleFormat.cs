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

        /// <summary>Every flag bit this reader knows how to interpret.</summary>
        internal const byte KnownEntryFlags = EntryFlagRaw;

        /// <summary>
        /// Upper bound on the entry count read from a header. A package that claims more entries
        /// than this is corrupt by construction; the bound keeps a damaged count from driving a
        /// long loop over a table that cannot exist.
        /// </summary>
        internal const int MaxEntryCount = 1_000_000;

        /// <summary>Maximum encoded relative-path length in bytes (matches MAX_PATH).</summary>
        internal const int MaxPathBytes = 260;

        private static readonly byte[] Magic =
        {
            (byte)'G', (byte)'U', (byte)'B', (byte)'N', (byte)'D', (byte)'L', (byte)'\x00', FormatVersionByte
        };

        private const byte FormatVersionByte = 0x01;

        /// <summary>Entry table record length for a given relative path (u16 prefix + path + fixed metadata).</summary>
        internal static int EntryLength(int pathByteCount) => 2 + pathByteCount + 8 + 8 + 32 + 32 + 1;

        /// <summary>Smallest possible entry table record: a one-byte path plus the fixed metadata.</summary>
        internal static int MinEntryRecordSize => EntryLength(1);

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

        /// <summary>
        /// Validates that <paramref name="relativePath"/> is a plain application-relative path that
        /// is safe to join to any directory on every supported OS.
        /// </summary>
        /// <returns>A human-readable reason when the path must be rejected, otherwise <c>null</c>.</returns>
        /// <remarks>
        /// Rejected: empty paths, more than <see cref="MaxPathBytes"/> UTF-8 bytes, backslashes,
        /// rooted paths, ':' (drive letters and NTFS alternate data streams), control characters,
        /// empty / '.' / '..' segments, and segments ending with a dot or a space (which Windows
        /// silently strips, so the file would not materialise under its own name).
        /// </remarks>
        internal static string? GetRelativePathError(string relativePath)
        {
            if (string.IsNullOrEmpty(relativePath))
                return "the path is empty.";
            if (relativePath.IndexOf('\\') >= 0)
                return "backslashes are not allowed; use '/' as the separator.";
            if (Encoding.UTF8.GetByteCount(relativePath) > MaxPathBytes)
                return "the path exceeds " + MaxPathBytes + " UTF-8 bytes.";
            if (relativePath[0] == '/')
                return "the path is rooted.";
            if (relativePath.IndexOf(':') >= 0)
                return "the path contains ':' (drive letters and alternate data streams are not allowed).";
            foreach (char c in relativePath)
            {
                if (c < 0x20 || c == 0x7F)
                    return "the path contains a control character.";
            }

            foreach (string segment in relativePath.Split('/'))
            {
                if (segment.Length == 0)
                    return "the path contains an empty segment ('//' or a trailing '/').";
                if (segment == "." || segment == "..")
                    return "the path contains a '.' or '..' segment.";
                if (segment[segment.Length - 1] == '.' || segment[segment.Length - 1] == ' ')
                    return "a segment ends with a dot or a space, which Windows silently strips.";
            }

            return null;
        }

        /// <summary>
        /// Validates one entry-table record: a safe relative path, non-negative values and no flag
        /// this reader cannot interpret (an unknown flag changes what the payload means, so
        /// guessing is not an option).
        /// </summary>
        /// <exception cref="PatchFormatException">Thrown when the record must not be exposed to callers.</exception>
        internal static void ValidateEntry(string relativePath, long offset, long length, byte flags)
        {
            string? pathError = GetRelativePathError(relativePath);
            if (pathError != null)
                throw new PatchFormatException($"Corrupt bundle: unsafe entry path '{relativePath}': {pathError}");

            if (offset < 0 || length < 0)
                throw new PatchFormatException(
                    $"Corrupt bundle: entry '{relativePath}' has a negative offset or length ({offset}, {length}).");

            if ((flags & ~KnownEntryFlags) != 0)
                throw new PatchFormatException(
                    $"Corrupt bundle: entry '{relativePath}' uses unknown flags 0x{flags:X2}; " +
                    $"this reader understands 0x{KnownEntryFlags:X2} only.");
        }

        /// <summary>Reads the 16-byte header, validating magic, version and entry count. Returns (flags, entryCount).</summary>
        internal static (ushort Flags, int EntryCount) ReadHeader(Stream stream)
        {
            byte[] header;
            try
            {
                header = BsdiffFormat.ReadExactly(stream, HeaderSize);
            }
            catch (EndOfStreamException ex)
            {
                throw new PatchFormatException("Corrupt bundle: the header is truncated.", ex);
            }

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
            if (entryCount > MaxEntryCount)
                throw new PatchFormatException(
                    $"Corrupt bundle: the entry count {entryCount} exceeds the supported maximum ({MaxEntryCount}).");
            return (flags, (int)entryCount);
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
