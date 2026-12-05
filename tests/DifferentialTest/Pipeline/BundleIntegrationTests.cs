using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using GeneralUpdate.Core.Models;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Differential;
using Xunit;

namespace DifferentialTest.Pipeline
{
    /// <summary>
    /// End-to-end integration tests for bundle mode: CleanAsync produces a single
    /// generalupdate.gubundle, DirtyAsync transparently unpacks it and applies the update
    /// (changed files patched, new files materialized, deleted files removed), and the final
    /// application directory is byte-identical to the loose-patch flow.
    /// </summary>
    public class BundleIntegrationTests : IDisposable
    {
        private readonly string _testDir;

        public BundleIntegrationTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"BundleE2E_{Guid.NewGuid()}");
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
                data[i] = (byte)(filler + i % 11);
            return data;
        }

        /// <summary>
        /// Builds source (old) and target (new) directories: one changed file, one new file,
        /// one deleted file.
        /// </summary>
        private (string Source, string Target) CreateVersionPair()
        {
            string source = Path.Combine(_testDir, "v1");
            string target = Path.Combine(_testDir, "v2");
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            Directory.CreateDirectory(Path.Combine(target, "sub"));

            File.WriteAllBytes(Path.Combine(source, "app.dll"), Content(64 * 1024, 0x10));          // changed
            File.WriteAllBytes(Path.Combine(source, "sub", "old.dat"), Content(1024, 0x20));         // deleted
            File.WriteAllBytes(Path.Combine(source, "keep.txt"), Encoding.ASCII.GetBytes("keep"));   // unchanged (not copied)

            File.WriteAllBytes(Path.Combine(target, "app.dll"), Content(64 * 1024, 0x30));           // changed
            File.WriteAllBytes(Path.Combine(target, "sub", "new.dat"), Content(2048, 0x40));         // new
            File.WriteAllBytes(Path.Combine(target, "keep.txt"), Encoding.ASCII.GetBytes("keep"));   // unchanged
            return (source, target);
        }

        private static string Sha256HexFile(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        [Fact]
        public async Task BundleFlow_ProducesSingleFile_AndAppliesCorrectly()
        {
            var (source, target) = CreateVersionPair();
            string patchDir = Path.Combine(_testDir, "patch");
            string appDir = Path.Combine(_testDir, "app");

            // Server: generate the bundle.
            var cleanPipeline = new DiffPipelineBuilder().WithBundleOutput().Build();
            await cleanPipeline.CleanAsync(source, target, patchDir);

            // The patch directory must contain exactly one file: the bundle container.
            var produced = Directory.EnumerateFiles(patchDir, "*", SearchOption.AllDirectories).ToList();
            Assert.Single(produced);
            Assert.EndsWith("generalupdate.gubundle", produced[0]);

            // Client: apply.
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(Path.Combine(appDir, "sub"));
            File.WriteAllBytes(Path.Combine(appDir, "app.dll"), Content(64 * 1024, 0x10));
            File.WriteAllBytes(Path.Combine(appDir, "sub", "old.dat"), Content(1024, 0x20));
            File.WriteAllBytes(Path.Combine(appDir, "keep.txt"), Encoding.ASCII.GetBytes("keep"));

            var dirtyPipeline = new DiffPipelineBuilder().WithBundleOutput().Build();
            await dirtyPipeline.DirtyAsync(appDir, patchDir);

            // Changed file patched to the exact target content.
            Assert.Equal(Sha256HexFile(Path.Combine(target, "app.dll")), Sha256HexFile(Path.Combine(appDir, "app.dll")));
            // New file materialized.
            Assert.True(File.Exists(Path.Combine(appDir, "sub", "new.dat")));
            Assert.Equal(Sha256HexFile(Path.Combine(target, "sub", "new.dat")), Sha256HexFile(Path.Combine(appDir, "sub", "new.dat")));
            // Deleted file removed via the bundled delete manifest.
            Assert.False(File.Exists(Path.Combine(appDir, "sub", "old.dat")));
            // Unchanged file untouched.
            Assert.Equal(Encoding.ASCII.GetBytes("keep"), File.ReadAllBytes(Path.Combine(appDir, "keep.txt")));
        }

        [Fact]
        public async Task BundleFlow_MatchesLooseFlowByteForByte()
        {
            var (source, target) = CreateVersionPair();

            string loosePatch = Path.Combine(_testDir, "loose");
            string bundlePatch = Path.Combine(_testDir, "bundled");
            string looseApp = Path.Combine(_testDir, "loose_app");
            string bundleApp = Path.Combine(_testDir, "bundle_app");

            // Both clients start from the same installed old version.
            foreach (var app in new[] { looseApp, bundleApp })
            {
                Directory.CreateDirectory(Path.Combine(app, "sub"));
                File.WriteAllBytes(Path.Combine(app, "app.dll"), Content(64 * 1024, 0x10));
                File.WriteAllBytes(Path.Combine(app, "sub", "old.dat"), Content(1024, 0x20));
                File.WriteAllBytes(Path.Combine(app, "keep.txt"), Encoding.ASCII.GetBytes("keep"));
            }

            // Loose flow.
            await new DiffPipelineBuilder().Build().CleanAsync(source, target, loosePatch);
            await new DiffPipelineBuilder().Build().DirtyAsync(looseApp, loosePatch);

            // Bundle flow.
            await new DiffPipelineBuilder().WithBundleOutput().Build().CleanAsync(source, target, bundlePatch);
            await new DiffPipelineBuilder().WithBundleOutput().Build().DirtyAsync(bundleApp, bundlePatch);

            // Final application directories must be byte-identical.
            var looseFiles = Directory.EnumerateFiles(looseApp, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(looseApp, f)).OrderBy(f => f).ToList();
            var bundleFiles = Directory.EnumerateFiles(bundleApp, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(bundleApp, f)).OrderBy(f => f).ToList();

            Assert.Equal(looseFiles, bundleFiles);
            foreach (var relative in looseFiles)
                Assert.Equal(Sha256HexFile(Path.Combine(looseApp, relative)), Sha256HexFile(Path.Combine(bundleApp, relative)));
        }

        [Fact]
        public async Task CorruptBundle_RefusesToApply()
        {
            var (source, target) = CreateVersionPair();
            string patchDir = Path.Combine(_testDir, "corrupt_patch");
            string appDir = Path.Combine(_testDir, "app");

            await new DiffPipelineBuilder().WithBundleOutput().Build().CleanAsync(source, target, patchDir);
            string bundle = Path.Combine(patchDir, "generalupdate.gubundle");
            var bytes = File.ReadAllBytes(bundle);
            bytes[^5] ^= 0xFF; // flip a byte inside the whole-package footer hash
            File.WriteAllBytes(bundle, bytes);

            Directory.CreateDirectory(appDir);
            File.WriteAllBytes(Path.Combine(appDir, "app.dll"), Content(64 * 1024, 0x10));

            // With StopOnFirstError the failure surfaces to the caller; nothing is applied.
            var ex = await Assert.ThrowsAnyAsync<PatchFormatException>(
                () => new DiffPipelineBuilder().WithStopOnFirstError().WithBundleOutput().Build().DirtyAsync(appDir, patchDir));
            Assert.False(File.Exists(Path.Combine(appDir, "sub", "new.dat")));
        }
    }
}
