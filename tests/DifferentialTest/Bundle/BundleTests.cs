using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Bundle
{
    /// <summary>
    /// Test cases for the GUBUNDLE1 container: round-trips, whole-package integrity, per-entry
    /// payload integrity, raw entries, and the equivalence guarantee — a bundle applied per entry
    /// must reproduce exactly the same application directory as loose per-file patches.
    /// </summary>
    public class BundleTests : IDisposable
    {
        private readonly string _testDir;

        public BundleTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"BundleTest_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        private static byte[] Data(int size, int seed)
        {
            var data = new byte[size];
            var random = new Random(seed);
            for (int i = 0; i < size; i += 512)
            {
                var chunk = new byte[Math.Min(512, size - i)];
                random.NextBytes(chunk);
                Array.Copy(chunk, 0, data, i, chunk.Length);
            }
            return data;
        }

        private static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
        }

        private static string Sha256HexFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        [Fact]
        public async Task RoundTrip_EntriesPreserved()
        {
            string bundlePath = Path.Combine(_testDir, "update.gubundle");
            var patchA = Data(4096, 1);
            var patchB = Data(2048, 2);

            using (var writer = new BundleWriter())
            {
                using (var s1 = new MemoryStream(patchA))
                    await writer.AddAsync("lib/core.dll", s1, Sha256Hex(Data(4096, 10)));
                using (var s2 = new MemoryStream(patchB))
                    await writer.AddAsync("bin/app.exe", s2, Sha256Hex(Data(2048, 20)));
                using (var output = File.Create(bundlePath))
                    writer.WriteTo(output);
            }

            using (var reader = BundleReader.OpenFile(bundlePath))
            {
                Assert.Equal(2, reader.EntryCount);
                var entries = reader.Entries.ToList();
                Assert.Equal("lib/core.dll", entries[0].RelativePath);
                Assert.Equal("bin/app.exe", entries[1].RelativePath);
                Assert.False(entries[0].IsRaw);
                Assert.Equal(patchA.Length, entries[0].Length);
                Assert.Equal(patchB.Length, entries[1].Length);

                using (var s = reader.OpenEntryStream(entries[0]))
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    Assert.Equal(patchA, ms.ToArray());
                }
            }
        }

        [Fact]
        public async Task WholePackageHashFlip_RefusesToOpen()
        {
            string bundlePath = Path.Combine(_testDir, "corrupt.gubundle");
            using (var writer = new BundleWriter())
            {
                using (var s = new MemoryStream(Data(1024, 3)))
                    await writer.AddAsync("a.bin", s, Sha256Hex(Data(1024, 30)));
                using (var output = File.Create(bundlePath))
                    writer.WriteTo(output);
            }

            var bytes = File.ReadAllBytes(bundlePath);
            bytes[^1] ^= 0xFF; // flip a footer hash byte
            File.WriteAllBytes(bundlePath, bytes);

            Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(bundlePath));
        }

        [Fact]
        public async Task PayloadFlip_DetectedByEntryHash()
        {
            string bundlePath = Path.Combine(_testDir, "payload.gubundle");
            using (var writer = new BundleWriter())
            {
                using (var s = new MemoryStream(Data(4096, 4)))
                    await writer.AddAsync("a.bin", s, Sha256Hex(Data(4096, 40)));
                using (var output = File.Create(bundlePath))
                    writer.WriteTo(output);
            }

            // Flip a byte inside the payload area (well past header/table, before footer).
            var bytes = File.ReadAllBytes(bundlePath);
            bytes[bytes.Length - 33 - 4096] ^= 0xFF;
            File.WriteAllBytes(bundlePath, bytes);

            // Whole-package footer is expected to fail too (it covers payloads); the reader must
            // refuse the package either way — payload corruption is never silently exposed.
            Assert.Throws<PatchFormatException>(() => BundleReader.OpenFile(bundlePath));
        }

        [Fact]
        public async Task RawEntry_MarkedAndReadable()
        {
            string bundlePath = Path.Combine(_testDir, "raw.gubundle");
            var rawFile = Data(2048, 5);
            using (var writer = new BundleWriter())
            {
                using (var s = new MemoryStream(rawFile))
                    await writer.AddAsync("new_asset.bin", s, isRaw: true);
                using (var output = File.Create(bundlePath))
                    writer.WriteTo(output);
            }

            using (var reader = BundleReader.OpenFile(bundlePath))
            {
                var entry = reader.Entries.Single();
                Assert.True(entry.IsRaw);
                Assert.Equal("0000000000000000000000000000000000000000000000000000000000000000", entry.TargetSha256Hex);
                using (var s = reader.OpenEntryStream(entry))
                using (var ms = new MemoryStream())
                {
                    s.CopyTo(ms);
                    Assert.Equal(rawFile, ms.ToArray());
                }
            }
        }

        [Fact]
        public async Task Writer_RejectsBackslashPaths()
        {
            using (var writer = new BundleWriter())
            {
                using (var s = new MemoryStream(Data(16, 6)))
                    await Assert.ThrowsAsync<ArgumentException>(
                        () => writer.AddAsync(@"dir\file.bin", s));
            }
        }

        [Fact]
        public async Task BundleEquivalence_SameResultAsLoosePatches()
        {
            // Acceptance: applying a bundle entry-by-entry produces a byte-identical application
            // directory compared to loose per-file patches.
            string appDir = Path.Combine(_testDir, "app");
            string looseDir = Path.Combine(_testDir, "loose");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(looseDir);

            string oldFile = Path.Combine(_testDir, "old.dat");
            string newFile = Path.Combine(_testDir, "new.dat");
            var oldBytes = Data(64 * 1024, 7);
            var newBytes = Data(64 * 1024, 8);
            Array.Copy(Data(256, 77), 0, newBytes, 20_000, 256); // a small edit
            File.WriteAllBytes(oldFile, oldBytes);
            File.WriteAllBytes(newFile, newBytes);

            // Loose route: one .patch, applied directly.
            string loosePatch = Path.Combine(looseDir, "app.dat.patch");
            await new BsdiffDiffer().CleanAsync(oldFile, newFile, loosePatch);
            string looseOut = Path.Combine(looseDir, "app.dat");
            await new BsdiffDiffer().DirtyAsync(oldFile, looseOut, loosePatch);

            // Bundle route: the same patch wrapped in a container.
            string bundlePath = Path.Combine(_testDir, "same.gubundle");
            using (var writer = new BundleWriter())
            {
                using (var patchStream = File.OpenRead(loosePatch))
                    await writer.AddAsync("app.dat", patchStream, Sha256HexFile(newFile));
                using (var output = File.Create(bundlePath))
                    writer.WriteTo(output);
            }

            string bundleOut = Path.Combine(appDir, "app.dat");
            using (var reader = BundleReader.OpenFile(bundlePath))
            {
                var entry = reader.Entries.Single();
                string scratchPatch = Path.Combine(_testDir, "entry.patch");
                using (var entryStream = reader.OpenEntryStream(entry))
                using (var patchFile = File.Create(scratchPatch))
                    entryStream.CopyTo(patchFile);

                // Entry payload integrity before applying.
                Assert.Equal(entry.PatchSha256Hex, Sha256HexFile(scratchPatch));

                await new BsdiffDiffer().DirtyAsync(oldFile, bundleOut, scratchPatch);
                Assert.Equal(entry.TargetSha256Hex, Sha256HexFile(bundleOut));
            }

            Assert.Equal(File.ReadAllBytes(looseOut), File.ReadAllBytes(bundleOut));
        }
    }
}
