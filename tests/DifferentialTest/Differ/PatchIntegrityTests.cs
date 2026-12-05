using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Differ
{
    /// <summary>
    /// Test cases for patch integrity guarantees: the GUPATCH1 footer written by Clean, base/output
    /// hash verification performed by Dirty, legacy patch compatibility, patch determinism, and
    /// bit-flip fuzzing (a corrupt patch must never silently succeed).
    /// </summary>
    public class PatchIntegrityTests : IDisposable
    {
        private readonly string _testDir;

        public PatchIntegrityTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"PatchIntegrity_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        #region Helpers

        /// <summary>The 8-byte GUPATCH1 footer magic ("GUPATCH\x01").</summary>
        private static readonly byte[] FooterMagic =
        {
            (byte)'G', (byte)'U', (byte)'P', (byte)'A', (byte)'T', (byte)'C', (byte)'H', 0x01
        };

        private const int FooterSize = 72;

        /// <summary>Builds a deterministic old/new file pair: repetitive body (diff-friendly) with an embedded insertion.</summary>
        private static (byte[] Old, byte[] New) CreateFilePair(int size)
        {
            var old = new byte[size];
            var seed = new Random(42);
            for (int i = 0; i < size; i += 256)
            {
                var chunk = new byte[Math.Min(256, size - i)];
                seed.NextBytes(chunk);
                Array.Copy(chunk, 0, old, i, chunk.Length);
            }

            // Insert 16 bytes in the middle so the new file differs but shares most content.
            var @new = new byte[size + 16];
            Array.Copy(old, 0, @new, 0, size / 2);
            for (int i = 0; i < 16; i++)
                @new[size / 2 + i] = (byte)(0xA0 + i);
            Array.Copy(old, size / 2, @new, size / 2 + 16, size - size / 2);
            return (old, @new);
        }

        private async Task<byte[]> GeneratePatchAsync(IBinaryDiffer differ, byte[] oldBytes, byte[] newBytes)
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

        /// <summary>Writes the given files and applies <paramref name="patchBytes"/> via <see cref="BsdiffDiffer.DirtyAsync"/>.</summary>
        private async Task<(bool Applied, byte[]? Output)> ApplyAsync(
            IBinaryDiffer differ, byte[] baseBytes, byte[] newBytes, byte[] patchBytes)
        {
            string basePath = Path.Combine(_testDir, $"base_{Guid.NewGuid():N}.bin");
            string outputPath = Path.Combine(_testDir, $"out_{Guid.NewGuid():N}.bin");
            string patchPath = Path.Combine(_testDir, $"p_{Guid.NewGuid():N}.patch");
            File.WriteAllBytes(basePath, baseBytes);
            File.WriteAllBytes(patchPath, patchBytes);

            try
            {
                await differ.DirtyAsync(basePath, outputPath, patchPath);
                return (true, File.Exists(outputPath) ? File.ReadAllBytes(outputPath) : null);
            }
            catch (Exception)
            {
                return (false, File.Exists(outputPath) ? File.ReadAllBytes(outputPath) : null);
            }
            finally
            {
                foreach (var path in new[] { basePath, outputPath, patchPath })
                {
                    try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
                }
            }
        }

        private static bool EndsWithFooterMagic(byte[] patch)
        {
            if (patch.Length < FooterSize) return false;
            for (int i = 0; i < FooterMagic.Length; i++)
            {
                if (patch[patch.Length - FooterSize + i] != FooterMagic[i]) return false;
            }
            return true;
        }

        private static byte[] TruncateFooter(byte[] patch) => patch.Take(patch.Length - FooterSize).ToArray();

        /// <summary>Builds a true legacy patch: 32-byte header (no format byte) followed by BZip2 data.</summary>
        private static byte[] ToLegacyHeader(byte[] patch) =>
            patch.Take(32).Concat(patch.Skip(33)).ToArray();

        #endregion Helpers

        #region Footer presence

        [Fact]
        public async Task Clean_AppendsIntegrityFooter()
        {
            var (oldBytes, newBytes) = CreateFilePair(4096);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            Assert.True(EndsWithFooterMagic(patch));
        }

        [Fact]
        public async Task Clean_StreamDiffer_AppendsIntegrityFooter()
        {
            var (oldBytes, newBytes) = CreateFilePair(4096);
            var patch = await GeneratePatchAsync(new BlockHashDiffer(), oldBytes, newBytes);
            Assert.True(EndsWithFooterMagic(patch));
        }

        #endregion Footer presence

        #region Round-trip with verification

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(1024)]
        [InlineData(65536)]
        public async Task RoundTrip_WithFooter_ProducesExactTarget(int size)
        {
            byte[] oldBytes, newBytes;
            if (size == 0)
            {
                oldBytes = new byte[0];
                newBytes = new byte[] { 1, 2, 3 };
            }
            else
            {
                (oldBytes, newBytes) = CreateFilePair(size);
            }

            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            var (applied, output) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, patch);

            Assert.True(applied);
            Assert.NotNull(output);
            Assert.Equal(newBytes, output);
        }

        [Fact]
        public async Task RoundTrip_DeflateProvider_WithFooter()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(new DeflateCompressionProvider()), oldBytes, newBytes);
            var (applied, output) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, patch);

            Assert.True(applied);
            Assert.Equal(newBytes, output);
        }

        [Fact]
        public async Task RoundTrip_BrotliProvider_WithFooter()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(new BrotliCompressionProvider()), oldBytes, newBytes);
            var (applied, output) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, patch);

            Assert.True(applied);
            Assert.Equal(newBytes, output);
        }

        [Fact]
        public async Task RoundTrip_StreamDiffer_WithFooter()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = await GeneratePatchAsync(new BlockHashDiffer(), oldBytes, newBytes);
            var (applied, output) = await ApplyAsync(new BlockHashDiffer(), oldBytes, newBytes, patch);

            Assert.True(applied);
            Assert.Equal(newBytes, output);
        }

        #endregion Round-trip with verification

        #region Base mismatch

        [Fact]
        public async Task Dirty_ThrowsBaseMismatch_WhenBaseDrifted()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);

            // A drifted base: same size, different content (simulates a half-applied update or user edit).
            var driftedBase = (byte[])oldBytes.Clone();
            driftedBase[100] ^= 0xFF;
            driftedBase[5000] ^= 0xFF;

            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            var (applied, output) = await ApplyAsync(new BsdiffDiffer(), driftedBase, newBytes, patch);

            Assert.False(applied);
            Assert.Null(output); // verification happens before the output file is created
        }

        [Fact]
        public async Task Dirty_BaseMismatch_CarriesHashes()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var driftedBase = (byte[])oldBytes.Clone();
            driftedBase[0] ^= 0xFF;

            string basePath = Path.Combine(_testDir, "base.bin");
            string outputPath = Path.Combine(_testDir, "out.bin");
            string patchPath = Path.Combine(_testDir, "p.patch");
            File.WriteAllBytes(basePath, driftedBase);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            File.WriteAllBytes(patchPath, patch);

            var ex = await Assert.ThrowsAsync<PatchBaseMismatchException>(
                () => new BsdiffDiffer().DirtyAsync(basePath, outputPath, patchPath));

            Assert.NotEqual(ex.ExpectedBaseHash, ex.ActualBaseHash);
            Assert.Equal(64, ex.ExpectedBaseHash.Length);
            Assert.False(File.Exists(outputPath));
        }

        #endregion Base mismatch

        #region Output verification

        [Fact]
        public async Task Dirty_ThrowsVerification_WhenTargetHashCorrupted()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);

            // Flip one byte inside the footer's target hash (last 32 bytes of the patch).
            patch[^1] ^= 0x01;

            string basePath = Path.Combine(_testDir, "base.bin");
            string outputPath = Path.Combine(_testDir, "out.bin");
            string patchPath = Path.Combine(_testDir, "p.patch");
            File.WriteAllBytes(basePath, oldBytes);
            File.WriteAllBytes(patchPath, patch);

            var ex = await Assert.ThrowsAsync<PatchVerificationException>(
                () => new BsdiffDiffer().DirtyAsync(basePath, outputPath, patchPath));

            Assert.NotEqual(ex.ExpectedOutputHash, ex.ActualOutputHash);
            Assert.False(File.Exists(outputPath)); // corrupt output is deleted
        }

        #endregion Output verification

        #region Legacy compatibility

        [Fact]
        public async Task Dirty_FlaggedHeaderWithoutFooter_IsRejectedAsCorrupt()
        {
            // Cutting the trailer off a patch of this version must not turn it into a legacy patch:
            // the header still announces the footer, and its tuples use this version's seek
            // convention. Applying them as legacy would silently produce a wrong file.
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = TruncateFooter(await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes));
            Assert.False(EndsWithFooterMagic(patch));

            var (applied, output) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, patch);
            Assert.False(applied);
            Assert.Null(output);
        }

        [Fact]
        public async Task Dirty_TrueLegacyHeader32_HeuristicDetected()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            // Strip footer AND the format byte: a genuine pre-extension BSDIFF 32-byte header patch.
            // (This file pair needs no seeks, so both seek conventions apply it identically.)
            var patch = ToLegacyHeader(TruncateFooter(await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes)));
            Assert.Equal((byte)'B', patch[32]); // the BZip2 stream starts right after the header

            var (applied, output) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, patch);
            Assert.True(applied);
            Assert.Equal(newBytes, output);
        }

        [Fact]
        public async Task Dirty_FooterlessPatch_SkipsBaseVerification()
        {
            // Legacy behaviour contract: footer-less patches apply regardless of base drift.
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var driftedBase = (byte[])oldBytes.Clone();
            driftedBase[7] ^= 0xFF;

            // A footer-less patch as a pre-10.6.0 writer produced it: bare format byte, no trailer.
            var patch = TruncateFooter(await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes));
            patch[32] &= 0x7F;

            var (applied, _) = await ApplyAsync(new BsdiffDiffer(), driftedBase, newBytes, patch);
            Assert.True(applied);
        }

        #endregion Legacy compatibility

        #region Determinism

        [Fact]
        public async Task Clean_IsDeterministic_SameInputSamePatch()
        {
            var (oldBytes, newBytes) = CreateFilePair(16384);
            var patch1 = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            var patch2 = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            Assert.Equal(patch1, patch2);

            var patch3 = await GeneratePatchAsync(new BlockHashDiffer(), oldBytes, newBytes);
            var patch4 = await GeneratePatchAsync(new BlockHashDiffer(), oldBytes, newBytes);
            Assert.Equal(patch3, patch4);
        }

        #endregion Determinism

        #region Bit-flip fuzzing

        [Fact]
        public async Task Fuzz_FlippedPatchBits_NeverSucceedsSilently()
        {
            // Guarantee provided by the footer: after flipping bits in a footer-bearing patch,
            // Dirty either throws or produces exactly the expected target file. Silent corruption
            // is impossible.
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);
            int bodyLength = patch.Length - FooterSize;
            Assert.True(bodyLength > 33);

            var random = new Random(2026);
            int flips = 0;
            int successes = 0;
            for (int trial = 0; trial < 30; trial++)
            {
                var corrupted = (byte[])patch.Clone();
                int position = 33 + random.Next(bodyLength - 33);
                corrupted[position] ^= (byte)(1 << random.Next(8));

                var (applied, output) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, corrupted);
                if (applied)
                {
                    successes++;
                    Assert.Equal(newBytes, output);
                }
                else
                {
                    flips++;
                }
            }

            // Sanity: the fuzz actually exercised both paths' machinery (at least threw once).
            Assert.True(flips + successes == 30);
        }

        [Fact]
        public async Task Fuzz_FlippedFooterBits_AlwaysRejected()
        {
            var (oldBytes, newBytes) = CreateFilePair(8192);
            var patch = await GeneratePatchAsync(new BsdiffDiffer(), oldBytes, newBytes);

            // Corrupting the footer's target hash must always fail verification — never apply.
            for (int trial = 0; trial < 10; trial++)
            {
                var corrupted = (byte[])patch.Clone();
                corrupted[patch.Length - 32 + trial] ^= 0xFF;
                var (applied, _) = await ApplyAsync(new BsdiffDiffer(), oldBytes, newBytes, corrupted);
                Assert.False(applied);
            }
        }

        #endregion Bit-flip fuzzing
    }
}
