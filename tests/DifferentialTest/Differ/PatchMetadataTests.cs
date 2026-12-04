using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Differ
{
    /// <summary>
    /// Test cases for PatchMetadata.ReadFooter: hashes recorded in the footer must match the
    /// files the patch was generated from/for; legacy footer-less patches cannot be inspected.
    /// </summary>
    public class PatchMetadataTests : IDisposable
    {
        private readonly string _testDir;

        public PatchMetadataTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"PatchMeta_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        private static string Sha256HexFile(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        [Fact]
        public async Task Read_ReturnsHashesMatchingSourceFiles()
        {
            string oldPath = Path.Combine(_testDir, "old.bin");
            string newPath = Path.Combine(_testDir, "new.bin");
            string patchPath = Path.Combine(_testDir, "p.patch");
            var oldBytes = new byte[4096];
            new Random(1).NextBytes(oldBytes);
            var newBytes = new byte[4100];
            new Random(2).NextBytes(newBytes);
            File.WriteAllBytes(oldPath, oldBytes);
            File.WriteAllBytes(newPath, newBytes);

            await new BsdiffDiffer().CleanAsync(oldPath, newPath, patchPath);

            var metadata = PatchMetadata.Read(patchPath);
            Assert.Equal(Sha256HexFile(oldPath), metadata.BaseSha256Hex);
            Assert.Equal(Sha256HexFile(newPath), metadata.TargetSha256Hex);
            Assert.Equal((byte)0x00, metadata.CompressionFormat); // BsdiffDiffer default = BZip2
        }

        [Fact]
        public void Read_LegacyFooterlessPatch_Throws()
        {
            string patchPath = Path.Combine(_testDir, "legacy.patch");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "TestData", "fx_legacy.patch"), patchPath);

            Assert.Throws<PatchFormatException>(() => PatchMetadata.Read(patchPath));
        }
    }
}
