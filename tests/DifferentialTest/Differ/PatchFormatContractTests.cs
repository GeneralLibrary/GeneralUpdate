using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Differ
{
    /// <summary>
    /// Pins the on-disk patch format contract introduced with the integrity footer:
    /// <list type="bullet">
    ///   <item>the header's format byte carries the footer flag (0x80|format), so releases before
    ///         10.6.0 — which accept 0x00-0x02 only — reject such patches instead of mis-applying them;</item>
    ///   <item>a flagged patch without a valid footer is a <see cref="PatchFormatException"/>, never a
    ///         silent downgrade to the footer-less seek convention;</item>
    ///   <item>each seek convention is exercised with tuples whose seeks are non-zero, for flagged and
    ///         for footer-less patches alike. Patches whose seeks are all zero apply identically under
    ///         both conventions and would prove nothing.</item>
    /// </list>
    /// </summary>
    public class PatchFormatContractTests : IDisposable
    {
        private const int HeaderSize = 32;
        private const int FooterSize = 72;
        private const byte FooterFlag = 0x80;

        private static readonly byte[] FooterMagic =
        {
            (byte)'G', (byte)'U', (byte)'P', (byte)'A', (byte)'T', (byte)'C', (byte)'H', 0x01
        };

        private readonly string _testDir;

        public PatchFormatContractTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"PatchFormat_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        #region Low-level patch construction

        private static void WriteInt64(long value, byte[] buffer, int offset)
        {
            long magnitude = Math.Abs(value);
            for (int i = 0; i < 8; i++)
                buffer[offset + i] = (byte)((magnitude >> (8 * i)) & (i == 7 ? 0x7F : 0xFF));
            if (value < 0)
                buffer[offset + 7] |= 0x80;
        }

        private static long ReadInt64(byte[] buffer, int offset)
        {
            long value = 0;
            for (int i = 7; i >= 0; i--)
                value = (value << 8) | (long)(i == 7 ? buffer[offset + i] & 0x7F : buffer[offset + i]);
            return (buffer[offset + 7] & 0x80) != 0 ? -value : value;
        }

        private static byte[] Compress(ICompressionProvider provider, byte[] data)
        {
            var output = new MemoryStream();
            using (var compressor = provider.CreateCompressStream(output))
                compressor.Write(data, 0, data.Length);
            return output.ToArray();
        }

        private static byte[] Decompress(ICompressionProvider provider, byte[] data)
        {
            using var input = new MemoryStream(data);
            using var decompressor = provider.CreateDecompressStream(input);
            using var output = new MemoryStream();
            decompressor.CopyTo(output);
            return output.ToArray();
        }

        private static byte[] EncodeControl(params (long Diff, long Extra, long Seek)[] tuples)
        {
            var buffer = new byte[tuples.Length * 24];
            for (int i = 0; i < tuples.Length; i++)
            {
                WriteInt64(tuples[i].Diff, buffer, i * 24);
                WriteInt64(tuples[i].Extra, buffer, i * 24 + 8);
                WriteInt64(tuples[i].Seek, buffer, i * 24 + 16);
            }
            return buffer;
        }

        /// <summary>
        /// Assembles a patch from its raw blocks. <paramref name="formatByte"/> is <c>null</c> for the
        /// upstream 32-byte header; pass <see cref="FooterFlag"/> | format together with the hashes to
        /// get a patch of this version.
        /// </summary>
        private static byte[] Assemble(byte? formatByte, ICompressionProvider provider, byte[] control, byte[] diff,
            byte[] extra, long newSize, byte[]? baseBytes = null, byte[]? targetBytes = null)
        {
            var stream = new MemoryStream();
            byte[] controlCompressed = Compress(provider, control);
            byte[] diffCompressed = Compress(provider, diff);
            byte[] extraCompressed = Compress(provider, extra);

            var header = new byte[HeaderSize];
            Encoding.ASCII.GetBytes("BSDIFF40", 0, 8).CopyTo(header, 0);
            WriteInt64(controlCompressed.Length, header, 8);
            WriteInt64(diffCompressed.Length, header, 16);
            WriteInt64(newSize, header, 24);
            stream.Write(header, 0, header.Length);
            if (formatByte.HasValue)
                stream.WriteByte(formatByte.Value);
            stream.Write(controlCompressed, 0, controlCompressed.Length);
            stream.Write(diffCompressed, 0, diffCompressed.Length);
            stream.Write(extraCompressed, 0, extraCompressed.Length);

            if (baseBytes != null && targetBytes != null)
            {
                stream.Write(FooterMagic, 0, FooterMagic.Length);
                stream.Write(SHA256.HashData(baseBytes), 0, 32);
                stream.Write(SHA256.HashData(targetBytes), 0, 32);
            }
            return stream.ToArray();
        }

        /// <summary>
        /// Turns a patch written by this version into the equivalent footer-less patch of a pre-10.6.0
        /// writer: the footer flag and the trailer are removed, and the control tuples are rewritten
        /// from the "seek before this tuple's diff read" convention to the historical "seek at the end
        /// of the tuple" one — the seek shifts one tuple later, and a leading seek becomes an empty
        /// first tuple. Returns the patch and the rewritten seeks, so a test can prove they are non-zero.
        /// </summary>
        private static (byte[] LegacyPatch, long[] Seeks) ToLegacyPatch(byte[] patch, ICompressionProvider provider)
        {
            long controlLength = ReadInt64(patch, 8);
            long diffLength = ReadInt64(patch, 16);
            long newSize = ReadInt64(patch, 24);
            byte bareFormat = (byte)(patch[HeaderSize] & 0x7F);

            int bodyStart = HeaderSize + 1;
            int extraStart = bodyStart + (int)(controlLength + diffLength);
            int bodyEnd = patch.Length - FooterSize;
            byte[] control = Decompress(provider, patch.Skip(bodyStart).Take((int)controlLength).ToArray());
            byte[] diff = Decompress(provider, patch.Skip(bodyStart + (int)controlLength).Take((int)diffLength).ToArray());
            byte[] extra = Decompress(provider, patch.Skip(extraStart).Take(bodyEnd - extraStart).ToArray());

            var tuples = new List<(long Diff, long Extra, long Seek)>();
            for (int offset = 0; offset < control.Length; offset += 24)
                tuples.Add((ReadInt64(control, offset), ReadInt64(control, offset + 8), ReadInt64(control, offset + 16)));

            // New convention: seek_i = (start of tuple i's diff) - (end of tuple i-1's diff).
            // Historical convention: seek'_i = (start of tuple i+1's diff) - (end of tuple i's diff).
            var legacy = new List<(long Diff, long Extra, long Seek)>();
            if (tuples.Count > 0 && tuples[0].Seek != 0)
                legacy.Add((0, 0, tuples[0].Seek)); // the first diff does not start at old offset 0
            for (int i = 0; i < tuples.Count; i++)
                legacy.Add((tuples[i].Diff, tuples[i].Extra, i + 1 < tuples.Count ? tuples[i + 1].Seek : 0));

            return (Assemble(bareFormat, provider, EncodeControl(legacy.ToArray()), diff, extra, newSize),
                tuples.Select(t => t.Seek).ToArray());
        }

        private async Task<byte[]> GenerateAsync(IBinaryDiffer differ, byte[] oldBytes, byte[] newBytes)
        {
            string oldPath = Path.Combine(_testDir, $"old_{Guid.NewGuid():N}.bin");
            string newPath = Path.Combine(_testDir, $"new_{Guid.NewGuid():N}.bin");
            string patchPath = Path.Combine(_testDir, $"patch_{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(oldPath, oldBytes);
            File.WriteAllBytes(newPath, newBytes);
            await differ.CleanAsync(oldPath, newPath, patchPath);
            byte[] patch = File.ReadAllBytes(patchPath);
            File.Delete(oldPath);
            File.Delete(newPath);
            File.Delete(patchPath);
            return patch;
        }

        private async Task<(Exception? Error, byte[]? Output)> ApplyAsync(byte[] baseBytes, byte[] patch)
        {
            string basePath = Path.Combine(_testDir, $"base_{Guid.NewGuid():N}.bin");
            string outputPath = Path.Combine(_testDir, $"out_{Guid.NewGuid():N}.bin");
            string patchPath = Path.Combine(_testDir, $"apply_{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(basePath, baseBytes);
            File.WriteAllBytes(patchPath, patch);
            try
            {
                await new BsdiffDiffer().DirtyAsync(basePath, outputPath, patchPath);
                return (null, File.Exists(outputPath) ? File.ReadAllBytes(outputPath) : null);
            }
            catch (Exception ex)
            {
                return (ex, File.Exists(outputPath) ? File.ReadAllBytes(outputPath) : null);
            }
            finally
            {
                foreach (var path in new[] { basePath, outputPath, patchPath })
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
                }
            }
        }

        private static (ICompressionProvider Provider, byte Format)[] Providers()
        {
            return new (ICompressionProvider, byte)[]
            {
                (new BZip2CompressionProvider(), 0x00),
                (new DeflateCompressionProvider(), 0x01),
                (new BrotliCompressionProvider(), 0x02),
                (new LzmaCompressionProvider(), 0x03),
            };
        }

        /// <summary>
        /// A file pair whose diff needs non-zero seeks for both differs. The new file prepends
        /// 17,000 unrelated bytes and drops the first 62,568 bytes of the old one. BlockHashDiffer
        /// scans in 64-byte steps and indexes the old file every 16 KB, so the first match is found
        /// at offset 19,968 against old offset 65,536 and extends 2,968 bytes backwards into the
        /// region it had deferred — which is exactly what makes it emit a diff tuple with a seek.
        /// (For files whose every seek is zero both conventions trivially agree.)
        /// </summary>
        private static (byte[] Old, byte[] New) SeekHeavyPair()
        {
            const int Prefix = 17_000, KeptFrom = 62_568;
            var random = new Random(2026);
            var old = new byte[128 * 1024];
            random.NextBytes(old);
            var unrelated = new byte[Prefix];
            random.NextBytes(unrelated);
            var @new = new byte[Prefix + old.Length - KeptFrom];
            Array.Copy(unrelated, @new, Prefix);
            Array.Copy(old, KeptFrom, @new, Prefix, old.Length - KeptFrom);
            return (old, @new);
        }

        #endregion

        #region Header flag

        public static IEnumerable<object[]> FlaggedWriters()
        {
            foreach (var (provider, format) in Providers())
            {
                yield return new object[] { nameof(BsdiffDiffer), format };
                yield return new object[] { nameof(BlockHashDiffer), format };
            }
        }

        [Theory]
        [MemberData(nameof(FlaggedWriters))]
        public async Task Header_SetsFooterFlag_ForEveryProvider(string differName, byte format)
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            var (provider, _) = Providers().First(p => p.Format == format);
            IBinaryDiffer differ = differName == nameof(BsdiffDiffer)
                ? new BsdiffDiffer(provider)
                : new BlockHashDiffer(provider, 64 * 1024, 128 * 1024 * 1024);

            byte[] patch = await GenerateAsync(differ, oldBytes, newBytes);

            // The flag sits on top of the bare provider id...
            Assert.Equal(FooterFlag | format, patch[HeaderSize]);
            // ...and the trailer it announces is present.
            Assert.Equal(FooterMagic, patch.Skip(patch.Length - FooterSize).Take(FooterMagic.Length).ToArray());

            // A release before 10.6.0 accepts the format bytes 0x00-0x02 only; it therefore fails on
            // "unsupported compression format" instead of applying the shifted seek convention.
            bool acceptedByPreFlagReader = patch[HeaderSize] <= 0x02;
            Assert.False(acceptedByPreFlagReader);

            var (error, output) = await ApplyAsync(oldBytes, patch);
            Assert.Null(error);
            Assert.Equal(newBytes, output);
        }

        [Fact]
        public async Task DamagedFooterMagic_IsRejected_NotDowngradedToLegacy()
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            byte[] patch = await GenerateAsync(new BsdiffDiffer(), oldBytes, newBytes);

            // Damage exactly the trailer's magic. The package hash is gone, but so is the anchor the
            // reader uses to tell this version's seek convention from the historical one.
            var damaged = (byte[])patch.Clone();
            for (int i = 0; i < FooterMagic.Length; i++)
                damaged[damaged.Length - FooterSize + i] ^= 0xFF;

            var (error, output) = await ApplyAsync(oldBytes, damaged);
            Assert.IsType<PatchFormatException>(error);
            Assert.Null(output); // no half-written result is left behind
        }

        [Fact]
        public async Task TruncatedFooter_IsRejected_NotDowngradedToLegacy()
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            byte[] patch = await GenerateAsync(new BsdiffDiffer(), oldBytes, newBytes);

            var truncated = patch.Take(patch.Length - FooterSize).ToArray();

            var (error, output) = await ApplyAsync(oldBytes, truncated);
            Assert.IsType<PatchFormatException>(error);
            Assert.Null(output);
        }

        [Fact]
        public async Task FooterWithoutHeaderFlag_IsRejected()
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            byte[] patch = await GenerateAsync(new BsdiffDiffer(), oldBytes, newBytes);

            // A trailer that the header does not announce: the seek convention is unknown.
            var unflagged = (byte[])patch.Clone();
            unflagged[HeaderSize] &= 0x7F;

            var (error, output) = await ApplyAsync(oldBytes, unflagged);
            Assert.IsType<PatchFormatException>(error);
            Assert.Null(output);
        }

        [Fact]
        public async Task TruncatedHeader_IsPatchFormatException()
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            byte[] patch = await GenerateAsync(new BsdiffDiffer(), oldBytes, newBytes);

            var (error, output) = await ApplyAsync(oldBytes, patch.Take(10).ToArray());
            Assert.IsType<PatchFormatException>(error);
            Assert.Null(output);
        }

        [Fact]
        public async Task TruncatedBlocks_ArePatchFormatException()
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            byte[] patch = await GenerateAsync(new BsdiffDiffer(), oldBytes, newBytes);

            // Keep the header and the trailer, cut inside the compressed blocks.
            var truncated = patch.Take(patch.Length / 2).Concat(patch.Skip(patch.Length - FooterSize)).ToArray();

            var (error, output) = await ApplyAsync(oldBytes, truncated);
            Assert.IsType<PatchFormatException>(error);
            Assert.Null(output);
        }

        [Fact]
        public async Task UndecodableBlocks_ArePatchFormatException()
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            byte[] patch = await GenerateAsync(new BsdiffDiffer(new DeflateCompressionProvider()), oldBytes, newBytes);

            // Overwrite the start of the compressed diff block with noise (the block is short here:
            // nearly every byte matches, so the diff itself is almost all zeros).
            var damaged = (byte[])patch.Clone();
            int diffStart = HeaderSize + 1 + (int)ReadInt64(patch, 8);
            int diffLength = (int)ReadInt64(patch, 16);
            var noise = new byte[Math.Min(256, diffLength)];
            new Random(7).NextBytes(noise);
            Array.Copy(noise, 0, damaged, diffStart, noise.Length);

            var (error, output) = await ApplyAsync(oldBytes, damaged);
            Assert.IsAssignableFrom<PatchException>(error);
            Assert.Null(output);
        }

        #endregion

        #region Seek conventions (non-zero seeks on both sides)

        private static readonly byte[] SeekBase = Encoding.ASCII.GetBytes("abcdef");
        private static readonly byte[] SeekExpected = Encoding.ASCII.GetBytes("abef");

        [Fact]
        public async Task SeekConvention_FlaggedPatch_SeeksBeforeItsOwnDiffRead()
        {
            byte[] diff = new byte[4]; // zeros: the output is the base bytes the seeks select
            byte[] patch = Assemble(FooterFlag | 0x01, new DeflateCompressionProvider(),
                EncodeControl((2, 0, 0), (2, 0, 2)), diff, Array.Empty<byte>(), SeekExpected.Length, SeekBase, SeekExpected);

            // Tuple 1 reads "ab" at offset 0; tuple 2 seeks +2 first and reads "ef" at offset 4.
            var (error, output) = await ApplyAsync(SeekBase, patch);
            Assert.Null(error);
            Assert.Equal(SeekExpected, output);
        }

        [Fact]
        public async Task SeekConvention_FlaggedPatch_WithHistoricalTupleOrder_FailsVerification()
        {
            byte[] diff = new byte[4];
            // The same bytes under the historical convention mean "read ab, then seek +2, read ef".
            // Under this version's convention they read "cd" after the first seek, producing "cdef".
            byte[] patch = Assemble(FooterFlag | 0x01, new DeflateCompressionProvider(),
                EncodeControl((2, 0, 2), (2, 0, 0)), diff, Array.Empty<byte>(), SeekExpected.Length, SeekBase, SeekExpected);

            var (error, output) = await ApplyAsync(SeekBase, patch);
            Assert.IsType<PatchVerificationException>(error);
            Assert.Null(output);
        }

        [Theory]
        [InlineData(-1, 0)] // upstream BSDIFF40: 32-byte header, BZip2 data
        [InlineData(0, 0)]  // pre-10.6.0 writer, BZip2
        [InlineData(1, 1)]  // pre-10.6.0 writer, Deflate
        [InlineData(2, 2)]  // pre-10.6.0 writer, Brotli
        public async Task SeekConvention_FooterlessPatch_SeeksAtTheEndOfTheTuple(int headerFormatByte, int providerFormat)
        {
            byte[] diff = new byte[4];
            var provider = Providers().First(p => p.Format == providerFormat).Provider;
            byte? formatByte = headerFormatByte < 0 ? null : (byte)headerFormatByte;
            byte[] patch = Assemble(formatByte, provider,
                EncodeControl((2, 0, 2), (2, 0, 0)), diff, Array.Empty<byte>(), SeekExpected.Length);

            var (error, output) = await ApplyAsync(SeekBase, patch);
            Assert.Null(error);
            Assert.Equal(SeekExpected, output);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task SeekConvention_GeneratedPatch_ConvertedToLegacyLayout_AppliesIdentically(bool useBlockHashDiffer)
        {
            var (oldBytes, newBytes) = SeekHeavyPair();
            ICompressionProvider provider = useBlockHashDiffer
                ? new DeflateCompressionProvider()
                : new BZip2CompressionProvider();
            IBinaryDiffer differ = useBlockHashDiffer
                ? new BlockHashDiffer(provider, 64 * 1024, 128 * 1024 * 1024)
                : new BsdiffDiffer(provider);

            byte[] flagged = await GenerateAsync(differ, oldBytes, newBytes);
            var (legacy, seeks) = ToLegacyPatch(flagged, provider);
            Assert.Contains(seeks, seek => seek != 0); // otherwise both conventions would trivially agree

            Assert.Equal(FooterFlag | provider.FormatVersion, flagged[HeaderSize]);
            var (flaggedError, flaggedOutput) = await ApplyAsync(oldBytes, flagged);
            Assert.Null(flaggedError);
            Assert.Equal(newBytes, flaggedOutput);

            var (legacyError, legacyOutput) = await ApplyAsync(oldBytes, legacy);
            Assert.Null(legacyError);
            Assert.Equal(newBytes, legacyOutput);
        }

        #endregion
    }
}
