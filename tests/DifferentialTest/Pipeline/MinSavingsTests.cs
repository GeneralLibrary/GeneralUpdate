using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Pipeline
{
    /// <summary>
    /// Test cases for WithMinSavings: patches that do not save enough compared to the full file
    /// are discarded and the new-version file ships verbatim.
    /// </summary>
    public class MinSavingsTests : IDisposable
    {
        private readonly string _testDir;

        public MinSavingsTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"MinSavings_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        private static byte[] Content(int size, byte filler)
        {
            var data = new byte[size];
            for (int i = 0; i < size; i++)
                data[i] = (byte)(filler + i % 7);
            return data;
        }

        private (string Source, string Target, string App) PrepareAppDirs(byte[] oldContent, byte[] newContent)
        {
            string source = Path.Combine(_testDir, "src");
            string target = Path.Combine(_testDir, "tgt");
            string app = Path.Combine(_testDir, "app");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            Directory.CreateDirectory(app);

            File.WriteAllBytes(Path.Combine(source, "data.bin"), oldContent);
            File.WriteAllBytes(Path.Combine(target, "data.bin"), newContent);
            File.WriteAllBytes(Path.Combine(app, "data.bin"), oldContent);
            return (source, target, app);
        }

        [Fact]
        public async Task PatchTooLarge_ShipsFullFileInstead()
        {
            // Unrelated random contents: the diff is essentially incompressible noise and
            // cannot reach 5% savings.
            var oldContent = new byte[128 * 1024];
            var newContent = new byte[128 * 1024];
            new Random(11).NextBytes(oldContent);
            new Random(22).NextBytes(newContent);
            var (source, target, app) = PrepareAppDirs(oldContent, newContent);
            string patchDir = Path.Combine(_testDir, "patch");

            await new DiffPipelineBuilder().WithMinSavings(0.05).Build().CleanAsync(source, target, patchDir);

            // The .patch was discarded; the verbatim new-version file ships instead.
            Assert.DoesNotContain(Directory.EnumerateFiles(patchDir, "*", SearchOption.AllDirectories),
                f => f.EndsWith(".patch", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(Directory.EnumerateFiles(patchDir, "*", SearchOption.AllDirectories),
                f => Path.GetFileName(f).Equals("data.bin", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task PatchSmallEnough_IsKept()
        {
            // Nearly identical contents: the diff is tiny and easily clears the threshold.
            var oldContent = Content(128 * 1024, 0x10);
            var newContent = (byte[])oldContent.Clone();
            newContent[2048] ^= 0xFF;
            var (source, target, app) = PrepareAppDirs(oldContent, newContent);
            string patchDir = Path.Combine(_testDir, "patch");

            await new DiffPipelineBuilder().WithMinSavings(0.05).Build().CleanAsync(source, target, patchDir);

            Assert.Contains(Directory.EnumerateFiles(patchDir, "*", SearchOption.AllDirectories),
                f => f.EndsWith("data.bin.patch", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task BlacklistedFormat_IsNeverShippedVerbatim()
        {
            // Dirty never copies .pdb/.json/... files into the application directory, so for those
            // the patch is the only delivery path: it must be kept even when it saves nothing.
            var oldContent = new byte[64 * 1024];
            var newContent = new byte[64 * 1024];
            new Random(33).NextBytes(oldContent);
            new Random(44).NextBytes(newContent);
            string source = Path.Combine(_testDir, "src");
            string target = Path.Combine(_testDir, "tgt");
            Directory.CreateDirectory(source);
            Directory.CreateDirectory(target);
            File.WriteAllBytes(Path.Combine(source, "symbols.pdb"), oldContent);
            File.WriteAllBytes(Path.Combine(target, "symbols.pdb"), newContent);
            string patchDir = Path.Combine(_testDir, "patch");

            await new DiffPipelineBuilder().WithMinSavings(0.05).Build().CleanAsync(source, target, patchDir);

            var files = Directory.EnumerateFiles(patchDir, "*", SearchOption.AllDirectories).ToList();
            Assert.Contains(files, f => f.EndsWith("symbols.pdb.patch", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, f => Path.GetFileName(f).Equals("symbols.pdb", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task DisabledByDefault_NeverDiscards()
        {
            var oldContent = Content(128 * 1024, 0x10);
            var newContent = Content(128 * 1024, 0xF0);
            var (source, target, app) = PrepareAppDirs(oldContent, newContent);
            string patchDir = Path.Combine(_testDir, "patch");

            await new DiffPipelineBuilder().Build().CleanAsync(source, target, patchDir);

            Assert.Contains(Directory.EnumerateFiles(patchDir, "*", SearchOption.AllDirectories),
                f => f.EndsWith(".patch", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Builder_RejectsOutOfRangeRatio()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new DiffPipelineBuilder().WithMinSavings(-0.01));
            Assert.Throws<ArgumentOutOfRangeException>(() => new DiffPipelineBuilder().WithMinSavings(1.0));
        }
    }
}
