using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GeneralUpdate.Differential;
using Xunit;

namespace DifferentialTest.Bundle
{
    /// <summary>
    /// Safety properties of the GUBUNDLE1 reader. A valid package hash only proves that the download
    /// is what the producer wrote, so everything the entry table claims is validated on top of it —
    /// these tests therefore build hostile bundles by hand and give them a correct package hash.
    /// </summary>
    public class BundleSafetyTests : IDisposable
    {
        private static readonly byte[] Magic = { (byte)'G', (byte)'U', (byte)'B', (byte)'N', (byte)'D', (byte)'L', 0x00, 0x01 };

        private sealed record Entry(string Path, byte[] Payload, long? Offset = null, long? Length = null, byte Flags = 0);

        private readonly string _testDir;

        public BundleSafetyTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"BundleSafety_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        #region Helpers

        private static byte[] Data(int size, int seed)
        {
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            return data;
        }

        private static void WriteInt64(long value, MemoryStream stream)
        {
            for (int i = 0; i < 8; i++)
                stream.WriteByte((byte)((ulong)value >> (8 * i)));
        }

        /// <summary>
        /// Serialises a bundle byte by byte (no <see cref="BundleWriter"/>: it refuses unsafe records,
        /// which are exactly what these tests need) and appends a correct whole-package SHA256.
        /// </summary>
        private static byte[] BuildRawBundle(params Entry[] entries)
        {
            var content = new MemoryStream();
            content.Write(Magic, 0, Magic.Length);
            content.WriteByte(0x00); // version field: version in the high byte, little-endian
            content.WriteByte(0x01);
            content.Write(new byte[] { 0x00, 0x00 }, 0, 2); // flags
            for (int i = 0; i < 4; i++)
                content.WriteByte((byte)((uint)entries.Length >> (8 * i)));

            long offset = 0;
            foreach (var entry in entries)
            {
                byte[] path = Encoding.UTF8.GetBytes(entry.Path);
                content.WriteByte((byte)path.Length);
                content.WriteByte((byte)(path.Length >> 8));
                content.Write(path, 0, path.Length);
                WriteInt64(entry.Offset ?? offset, content);
                WriteInt64(entry.Length ?? entry.Payload.Length, content);
                content.Write(SHA256.HashData(entry.Payload), 0, 32);
                content.Write(new byte[32], 0, 32); // target hash (unused here)
                content.WriteByte(entry.Flags);
                offset += entry.Payload.Length;
            }

            foreach (var entry in entries)
                content.Write(entry.Payload, 0, entry.Payload.Length);

            byte[] body = content.ToArray();
            return body.Concat(SHA256.HashData(body)).ToArray();
        }

        private string WriteBundle(byte[] bytes, string name = "test.gubundle")
        {
            string path = Path.Combine(_testDir, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        #endregion

        #region Entry paths

        public static IEnumerable<object[]> UnsafePaths()
        {
            yield return new object[] { "../outside.txt" };
            yield return new object[] { "a/../../outside.txt" };
            yield return new object[] { "a/.." };
            yield return new object[] { "/tmp/outside.txt" };
            yield return new object[] { "C:/outside.txt" };
            yield return new object[] { "dir/./file.txt" };
            yield return new object[] { "dir//file.txt" };
            yield return new object[] { "dir/" };
            yield return new object[] { "dir\\file.txt" };
            yield return new object[] { "file.txt:hidden-stream" };
            yield return new object[] { "dir./file.txt" };
            yield return new object[] { "" };
        }

        [Theory]
        [MemberData(nameof(UnsafePaths))]
        public void UnsafeEntryPath_IsRejectedAndNothingIsWritten(string entryPath)
        {
            byte[] bundle = BuildRawBundle(new Entry(entryPath, Data(64, 1)));
            string path = WriteBundle(bundle);
            string extractRoot = Path.Combine(_testDir, "extract");
            string outside = Path.GetFullPath(Path.Combine(extractRoot, entryPath.Replace('/', Path.DirectorySeparatorChar)));

            var error = Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(path));
            Assert.Contains(entryPath, error.Message, StringComparison.OrdinalIgnoreCase);

            Directory.CreateDirectory(extractRoot);
            Assert.False(File.Exists(outside), "a rejected bundle must not have written anything");
            Assert.Empty(Directory.GetFiles(extractRoot, "*", SearchOption.AllDirectories));
        }

        [Theory]
        [InlineData("../outside.txt")]
        [InlineData("/outside.txt")]
        [InlineData("a/../../outside.txt")]
        [InlineData("file.txt:stream")]
        public async Task Writer_RejectsUnsafePaths(string entryPath)
        {
            using var writer = new BundleWriter();
            using var payload = new MemoryStream(Data(16, 2));
            await Assert.ThrowsAsync<ArgumentException>(() => writer.AddAsync(entryPath, payload, Sha256Hex(Data(16, 2))));
        }

        private static string Sha256Hex(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

        #endregion

        #region Entry table

        public static IEnumerable<object[]> OutOfRangeCases()
        {
            yield return new object[] { 100L, null };            // offset beyond the payload area
            yield return new object[] { null, 65L };             // length reaches past the payload area
            yield return new object[] { -1L, null };             // negative offset
            yield return new object[] { null, -1L };             // negative length
            yield return new object[] { long.MaxValue, 1L };     // must be checked without overflowing
            yield return new object[] { 0L, long.MaxValue };
        }

        [Theory]
        [MemberData(nameof(OutOfRangeCases))]
        public void OutOfRangeEntry_IsRejected(long? offset, long? length)
        {
            // One 64-byte payload: any range other than [0, 64) must be refused.
            byte[] bundle = BuildRawBundle(new Entry("a.bin", Data(64, 3), offset, length));
            string path = WriteBundle(bundle);

            Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(path));
        }

        [Fact]
        public void UnknownEntryFlags_AreRejected()
        {
            byte[] bundle = BuildRawBundle(new Entry("a.bin", Data(64, 4), Flags: 0x02));
            string path = WriteBundle(bundle);

            var error = Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(path));
            Assert.Contains("flags", error.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ImpossibleEntryCount_IsRejected()
        {
            // The header claims far more entries than the table holds; the loop over the table must
            // stop with a format error rather than read past the package.
            var content = new MemoryStream();
            content.Write(Magic, 0, Magic.Length);
            content.Write(new byte[] { 0x00, 0x01, 0x00, 0x00 }, 0, 4);
            var count = BitConverter.GetBytes(uint.MaxValue);
            content.Write(count, 0, 4);
            content.Write(new byte[64], 0, 64);
            byte[] body = content.ToArray();
            string path = WriteBundle(body.Concat(SHA256.HashData(body)).ToArray());

            Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(path));
        }

        [Fact]
        public void TruncatedEntryTable_IsRejected()
        {
            // Two announced entries, one record present.
            var content = new MemoryStream();
            content.Write(Magic, 0, Magic.Length);
            content.Write(new byte[] { 0x00, 0x01, 0x00, 0x00 }, 0, 4);
            content.Write(new byte[] { 0x02, 0x00, 0x00, 0x00 }, 0, 4);
            content.Write(new byte[84], 0, 84); // one minimal record (1-byte path)
            byte[] body = content.ToArray();
            string path = WriteBundle(body.Concat(SHA256.HashData(body)).ToArray());

            Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(path));
        }

        [Fact]
        public void EntryFromAnotherBundle_IsRejected()
        {
            string first = WriteBundle(BuildRawBundle(new Entry("a.bin", Data(64, 5))), "first.gubundle");
            string second = WriteBundle(BuildRawBundle(new Entry("b.bin", Data(64, 6))), "second.gubundle");

            using var readerA = BundleReader.OpenFile(first);
            using var readerB = BundleReader.OpenFile(second);
            Assert.Throws<PatchFormatException>(() => readerB.OpenEntryStream(readerA.Entries.Single()));
        }

        #endregion

        #region Extraction

        [Fact]
        public async Task Extraction_RejectsTamperedPayload_EvenWithValidPackageHash()
        {
            byte[] payload = Data(4096, 7);
            string path;
            using (var writer = new BundleWriter())
            {
                using (var stream = new MemoryStream(payload))
                    await writer.AddAsync("app/data.bin", stream, isRaw: true);
                using (var output = File.Create(Path.Combine(_testDir, "build.gubundle")))
                    writer.WriteTo(output);
                path = Path.Combine(_testDir, "build.gubundle");
            }

            // Tamper with the payload and recompute the package hash: only the per-entry SHA256
            // can still tell that the bytes are not what the entry table describes.
            byte[] bytes = File.ReadAllBytes(path);
            bytes[bytes.Length - 32 - 100] ^= 0xFF;
            byte[] body = bytes.Take(bytes.Length - 32).ToArray();
            byte[] tampered = body.Concat(SHA256.HashData(body)).ToArray();
            path = WriteBundle(tampered, "tampered.gubundle");

            string root = Path.Combine(_testDir, "extract");
            using var reader = BundleReader.OpenFile(path);
            await Assert.ThrowsAsync<PatchFormatException>(() => reader.ExtractToDirectoryAsync(root));

            Assert.False(File.Exists(Path.Combine(root, "app", "data.bin")));
            Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories)); // no unverified temp file either
        }

        [Fact]
        public async Task Extraction_WritesNestedPaths_OverwritesExisting_AndLeavesNoTempFile()
        {
            byte[] a = Data(2048, 8), b = Data(1024, 9);
            string path;
            using (var writer = new BundleWriter())
            {
                using (var stream = new MemoryStream(a))
                    await writer.AddAsync("lib/native/module.dll", stream, isRaw: true);
                using (var stream = new MemoryStream(b))
                    await writer.AddAsync("config/settings.json", stream, isRaw: true);
                using (var output = File.Create(Path.Combine(_testDir, "ok.gubundle")))
                    writer.WriteTo(output);
                path = Path.Combine(_testDir, "ok.gubundle");
            }

            string root = Path.Combine(_testDir, "app");
            Directory.CreateDirectory(Path.Combine(root, "lib", "native"));
            File.WriteAllBytes(Path.Combine(root, "lib", "native", "module.dll"), new byte[] { 1, 2, 3 }); // stale loose copy

            using (var reader = BundleReader.OpenFile(path))
                await reader.ExtractToDirectoryAsync(root);

            Assert.Equal(a, File.ReadAllBytes(Path.Combine(root, "lib", "native", "module.dll")));
            Assert.Equal(b, File.ReadAllBytes(Path.Combine(root, "config", "settings.json")));
            Assert.Equal(2, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
        }

        [Fact]
        public void OpenFile_WhenValidationFails_ReleasesTheFile()
        {
            string path = WriteBundle(BuildRawBundle(new Entry("../outside.txt", Data(64, 10))), "locked.gubundle");

            Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(path));

            // A leaked read handle would make this delete fail with a sharing violation on Windows.
            File.Delete(path);
            Assert.False(File.Exists(path));
        }

        [Fact]
        public async Task EntryStreams_ReadConcurrently_WithoutMixingBytes()
        {
            byte[] first = Data(2 * 1024 * 1024, 11), second = Data(2 * 1024 * 1024, 12), third = Data(1024 * 1024, 13);
            string path;
            using (var writer = new BundleWriter())
            {
                using (var stream = new MemoryStream(first))
                    await writer.AddAsync("one.bin", stream, isRaw: true);
                using (var stream = new MemoryStream(second))
                    await writer.AddAsync("two.bin", stream, isRaw: true);
                using (var stream = new MemoryStream(third))
                    await writer.AddAsync("three.bin", stream, isRaw: true);
                using (var output = File.Create(Path.Combine(_testDir, "parallel.gubundle")))
                    writer.WriteTo(output);
                path = Path.Combine(_testDir, "parallel.gubundle");
            }

            using var reader = BundleReader.OpenFile(path);
            var entries = reader.Entries.ToList();

            // Each reader starts at a different offset and alternates between short reads, long
            // reads and seeks, so that seek/read pairs of different entries interleave heavily.
            async Task<byte[]> DrainAsync(BundleEntry entry, int seed)
            {
                using var stream = reader.OpenEntryStream(entry);
                var result = new MemoryStream();
                var random = new Random(seed);
                var buffer = new byte[256 * 1024];
                while (result.Length < stream.Length)
                {
                    int requested = random.Next(1, buffer.Length + 1);
                    int read = await stream.ReadAsync(buffer, 0, requested);
                    Assert.True(read > 0);
                    result.Write(buffer, 0, read);
                }
                return result.ToArray();
            }

            byte[][] results = await Task.WhenAll(DrainAsync(entries[0], 1), DrainAsync(entries[1], 2), DrainAsync(entries[2], 3));

            Assert.Equal(first, results[0]);
            Assert.Equal(second, results[1]);
            Assert.Equal(third, results[2]);
        }

        #endregion
    }
}
