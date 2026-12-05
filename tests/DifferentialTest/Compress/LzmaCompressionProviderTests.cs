using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Compress
{
    /// <summary>
    /// Test cases for the LZMA compression provider: stream round-trips at every level, chunked
    /// reads exercising the incremental decoder (including match-overshoot stashing), and the
    /// full BSDIFF patch chain with LZMA-compressed patch blocks.
    /// </summary>
    public class LzmaCompressionProviderTests
    {
        private static byte[] RandomData(int size, int seed)
        {
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            return data;
        }

        private static byte[] RepetitiveData(int size)
        {
            var data = new byte[size];
            for (int i = 0; i < size; i++)
                data[i] = (byte)(i % 13 == 0 ? i % 251 : 7);
            return data;
        }

        private static byte[] Compress(byte[] data, LzmaProperties? properties = null)
        {
            var provider = properties == null
                ? new LzmaCompressionProvider()
                : new LzmaCompressionProvider(properties);
            using var output = new MemoryStream();
            using (var encoder = provider.CreateCompressStream(output))
            {
                encoder.Write(data, 0, data.Length);
            }
            return output.ToArray();
        }

        private static byte[] Decompress(byte[] compressed)
        {
            var provider = new LzmaCompressionProvider();
            using var input = new MemoryStream(compressed);
            using var decoder = provider.CreateDecompressStream(input);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                output.Write(buffer, 0, read);
            return output.ToArray();
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(6)]
        [InlineData(9)]
        public void RoundTrip_AllLevels_RestoresExactData(int level)
        {
            var data = RandomData(64 * 1024, level * 7 + 1);
            var compressed = Compress(data, new LzmaProperties { Level = level });
            Assert.Equal(data, Decompress(compressed));
        }

        [Fact]
        public void RoundTrip_RepetitiveData_CompressesWell()
        {
            var data = RepetitiveData(128 * 1024);
            var compressed = Compress(data);
            Assert.True(compressed.Length < data.Length / 10, $"LZMA compressed {data.Length}B to {compressed.Length}B");
            Assert.Equal(data, Decompress(compressed));
        }

        [Fact]
        public void RoundTrip_EmptyInput()
        {
            var compressed = Compress(Array.Empty<byte>());
            Assert.Equal(Array.Empty<byte>(), Decompress(compressed));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(13)]
        [InlineData(1024)]
        public void RoundTrip_SmallInputs(int size)
        {
            var data = RandomData(size, size);
            Assert.Equal(data, Decompress(Compress(data)));
        }

        [Fact]
        public void Read_ByteByByte_MatchesOriginal()
        {
            // Forces the incremental decoder through many tiny reads, exercising the
            // match-overshoot pending buffer.
            var data = RepetitiveData(32 * 1024);
            var compressed = Compress(data);

            using var input = new MemoryStream(compressed);
            using var decoder = new LzmaCompressionProvider().CreateDecompressStream(input);
            var output = new byte[data.Length];
            var random = new Random(7);
            int position = 0;
            while (position < output.Length)
            {
                int chunk = random.Next(1, 4);
                int read = decoder.Read(output, position, Math.Min(chunk, output.Length - position));
                Assert.True(read > 0);
                position += read;
            }
            Assert.Equal(data, output);
        }

        [Fact]
        public void Read_AfterExhaustion_ReturnsZero()
        {
            var data = RandomData(1024, 3);
            var compressed = Compress(data);
            using var input = new MemoryStream(compressed);
            using var decoder = new LzmaCompressionProvider().CreateDecompressStream(input);

            var output = new byte[data.Length];
            int total = 0, read;
            while ((read = decoder.Read(output, total, output.Length - total)) > 0)
                total += read;
            Assert.Equal(data.Length, total);

            Assert.Equal(0, decoder.Read(output, 0, output.Length));
        }

        [Fact]
        public void Provider_FormatVersion_Is0x03()
        {
            Assert.Equal((byte)0x03, new LzmaCompressionProvider().FormatVersion);
        }

        [Fact]
        public void Provider_RejectsInvalidLevel()
        {
            Assert.ThrowsAny<ArgumentException>(() => new LzmaCompressionProvider(new LzmaProperties { Level = 0 }));
            Assert.ThrowsAny<ArgumentException>(() => new LzmaCompressionProvider(new LzmaProperties { Level = 10 }));
        }

        [Fact]
        public async Task BsdiffDiffer_LzmaPatch_FullRoundTrip()
        {
            string dir = Path.Combine(Path.GetTempPath(), $"LzmaPatch_{Guid.NewGuid()}");
            Directory.CreateDirectory(dir);
            try
            {
                var oldBytes = RepetitiveData(32 * 1024);
                var newBytes = RepetitiveData(32 * 1024);
                Array.Copy(RandomData(64, 99), 0, newBytes, 4096, 64); // small modification

                string oldPath = Path.Combine(dir, "old.bin");
                string newPath = Path.Combine(dir, "new.bin");
                string patchPath = Path.Combine(dir, "p.patch");
                string outPath = Path.Combine(dir, "out.bin");
                File.WriteAllBytes(oldPath, oldBytes);
                File.WriteAllBytes(newPath, newBytes);

                await new BsdiffDiffer(new LzmaCompressionProvider()).CleanAsync(oldPath, newPath, patchPath);
                await new BsdiffDiffer().DirtyAsync(oldPath, outPath, patchPath);

                Assert.Equal(newBytes, File.ReadAllBytes(outPath));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { /* ignore */ }
            }
        }
    }
}
