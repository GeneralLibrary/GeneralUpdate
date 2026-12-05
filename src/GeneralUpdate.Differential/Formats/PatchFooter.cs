using System;
using System.IO;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>
    /// The fixed-size integrity trailer appended to every patch written by this library
    /// (format "GUPATCH1"): magic, SHA256 of the base file the patch was generated against,
    /// and SHA256 of the file the patch must produce.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The trailer sits <em>after</em> the BSDIFF extra block. It is announced by
    /// <see cref="HeaderFlag"/> in the header's compression-format byte (offset 32): a reader of
    /// this version requires a valid footer whenever that flag is set, so a damaged trailer turns
    /// into a <c>PatchFormatException</c> instead of silently downgrading the patch to the legacy
    /// seek convention without verification. Releases before 10.6.0 accept format bytes 0x00-0x02
    /// only and reject flagged patches with "unsupported compression format" rather than
    /// mis-applying them.
    /// </para>
    /// <para>
    /// Layout (72 bytes):
    /// <list type="table">
    ///   <item><term>0..7</term><description>magic <c>"GUPATCH\x01"</c> (version byte 0x01)</description></item>
    ///   <item><term>8..39</term><description>SHA256 of the base (old) file</description></item>
    ///   <item><term>40..71</term><description>SHA256 of the target (new) file</description></item>
    /// </list>
    /// </para>
    /// </remarks>
    internal sealed class PatchFooter
    {
        /// <summary>Total footer size in bytes.</summary>
        internal const int Size = 72;

        /// <summary>
        /// Bit 7 of the header's compression-format byte. Set by every encoder of this version on
        /// top of the bare provider id (0x00 BZip2, 0x01 Deflate, 0x02 Brotli, 0x03 LZMA), i.e.
        /// 0x80-0x83. It marks both the presence of this trailer and the seek convention of the
        /// control tuples that goes with it.
        /// </summary>
        internal const byte HeaderFlag = 0x80;

        /// <summary>Mask isolating the bare provider id in a header format byte.</summary>
        internal const byte CompressionFormatMask = 0x7F;

        /// <summary>Builds the header format byte for a patch written with <paramref name="compressionFormat"/>.</summary>
        internal static byte EncodeHeaderByte(byte compressionFormat) => (byte)(HeaderFlag | compressionFormat);

        private const int MagicLength = 8;
        private const byte FormatVersionByte = 0x01;

        private static readonly byte[] Magic =
        {
            (byte)'G', (byte)'U', (byte)'P', (byte)'A', (byte)'T', (byte)'C', (byte)'H', FormatVersionByte
        };

        private readonly byte[] _baseHash;
        private readonly byte[] _targetHash;

        private PatchFooter(byte[] baseHash, byte[] targetHash)
        {
            _baseHash = baseHash;
            _targetHash = targetHash;
        }

        /// <summary>Creates a footer for a patch generated from <paramref name="baseHash"/> producing <paramref name="targetHash"/>.</summary>
        internal static PatchFooter Create(byte[] baseHash, byte[] targetHash)
        {
            if (baseHash == null || baseHash.Length != 32)
                throw new ArgumentException("Base hash must be a 32-byte SHA256 value.", nameof(baseHash));
            if (targetHash == null || targetHash.Length != 32)
                throw new ArgumentException("Target hash must be a 32-byte SHA256 value.", nameof(targetHash));
            return new PatchFooter(baseHash, targetHash);
        }

        /// <summary>Gets the SHA256 hash of the base file the patch was generated against.</summary>
        internal byte[] BaseHash => (byte[])_baseHash.Clone();

        /// <summary>Gets the SHA256 hash of the file the patch must produce.</summary>
        internal byte[] TargetHash => (byte[])_targetHash.Clone();

        /// <summary>Appends the footer to <paramref name="output"/>.</summary>
        internal void Write(Stream output)
        {
            output.Write(Magic, 0, MagicLength);
            output.Write(_baseHash, 0, _baseHash.Length);
            output.Write(_targetHash, 0, _targetHash.Length);
        }

        /// <summary>
        /// Probes <paramref name="patchStream"/> for a footer in its trailing <see cref="Size"/> bytes.
        /// The stream's position is restored on every exit path.
        /// </summary>
        /// <param name="patchStream">A readable, seekable patch stream positioned anywhere.</param>
        /// <param name="footer">The parsed footer, or <c>null</c> when absent or malformed.</param>
        /// <returns><c>true</c> when a footer with a valid magic is present.</returns>
        internal static bool TryRead(Stream patchStream, out PatchFooter? footer)
        {
            footer = null;
            if (patchStream == null || !patchStream.CanRead || !patchStream.CanSeek)
                return false;

            long originalPosition = patchStream.Position;
            try
            {
                if (patchStream.Length < Size)
                    return false;

                patchStream.Seek(-Size, SeekOrigin.End);
                byte[] bytes = BsdiffFormat.ReadExactly(patchStream, Size);

                for (int i = 0; i < MagicLength; i++)
                {
                    if (bytes[i] != Magic[i])
                        return false;
                }

                byte[] baseHash = new byte[32];
                byte[] targetHash = new byte[32];
                Buffer.BlockCopy(bytes, MagicLength, baseHash, 0, 32);
                Buffer.BlockCopy(bytes, MagicLength + 32, targetHash, 0, 32);
                footer = new PatchFooter(baseHash, targetHash);
                return true;
            }
            finally
            {
                patchStream.Position = originalPosition;
            }
        }
    }
}
