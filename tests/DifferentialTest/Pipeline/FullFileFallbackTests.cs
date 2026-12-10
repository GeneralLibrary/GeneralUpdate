using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Core.Models;
using GeneralUpdate.Core.Pipeline;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Pipeline
{
    /// <summary>
    /// Test cases for the full-file fallback integration: when a patch fails integrity
    /// verification (base mismatch / output corruption / corrupt patch), a pipeline configured with
    /// <see cref="DiffPipelineOptions.FullFileFallback"/> completes the update from the full file,
    /// while an unconfigured pipeline keeps the original file and reports the error via progress.
    /// </summary>
    public class FullFileFallbackTests : IDisposable
    {
        private readonly string _testDir;

        public FullFileFallbackTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"FallbackTest_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        #region Helpers

        private static byte[] Content(int size, byte filler)
        {
            var data = new byte[size];
            for (int i = 0; i < size; i++)
                data[i] = (byte)(filler + i % 7);
            return data;
        }

        /// <summary>
        /// Creates: appDir\app.bin (old content), patchDir\app.bin.patch (patch from a DIFFERENT
        /// base — guaranteeing a base-mismatch on apply), fullDir\app.bin (the true new content).
        /// Returns all paths. <paramref name="root"/> overrides the directory the fixture is built in.
        /// </summary>
        private (string AppFile, string PatchFile, string FullFile) CreateMismatchedFixture(
            byte[] oldContent, byte[] driftedBaseContent, byte[] newContent, string? root = null)
        {
            string rootDir = root ?? _testDir;
            string appDir = Path.Combine(rootDir, "app");
            string patchDir = Path.Combine(rootDir, "patch");
            string fullDir = Path.Combine(rootDir, "full");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(patchDir);
            Directory.CreateDirectory(fullDir);

            string appFile = Path.Combine(appDir, "app.bin");
            string baseFile = Path.Combine(rootDir, "drifted_base.bin");
            string newFile = Path.Combine(rootDir, "new.bin");
            string patchFile = Path.Combine(patchDir, "app.bin.patch");
            string fullFile = Path.Combine(fullDir, "app.bin");

            File.WriteAllBytes(appFile, oldContent);
            File.WriteAllBytes(baseFile, driftedBaseContent);
            File.WriteAllBytes(newFile, newContent);
            File.WriteAllBytes(fullFile, newContent);

            new BsdiffDiffer().CleanAsync(baseFile, newFile, patchFile).GetAwaiter().GetResult();
            return (appFile, patchFile, fullFile);
        }

        private sealed class ProgressRecorder : IProgress<DiffProgress>
        {
            public readonly List<DiffProgress> Entries = new();

            public void Report(DiffProgress value) => Entries.Add(value);

            public bool HasError => Entries.Any(e => !string.IsNullOrEmpty(e.Error));
        }

        #endregion Helpers

        [Fact]
        public async Task DirtyAsync_TruncatedPatch_WithFallback_RestoresFromFullFile()
        {
            // A download cut short is the most likely corrupt patch in practice. Its decoder failure
            // must reach the fallback as a PatchException, not escape as a raw stream exception.
            var oldContent = Content(32 * 1024, 0x10);
            var newContent = Content(48 * 1024, 0x40);
            var (appFile, patchFile, fullFile) = CreateMismatchedFixture(oldContent, oldContent, newContent);
            byte[] patch = File.ReadAllBytes(patchFile);
            File.WriteAllBytes(patchFile, patch.Take(patch.Length / 2).ToArray());

            int fallbackCalls = 0;
            var recorder = new ProgressRecorder();
            var pipeline = new DiffPipelineBuilder()
                .WithFullFileFallback((_, _) =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    return Task.FromResult(fullFile);
                })
                .Build();

            await pipeline.DirtyAsync(Path.GetDirectoryName(appFile)!, Path.GetDirectoryName(patchFile)!, recorder);

            Assert.Equal(1, fallbackCalls);
            Assert.False(recorder.HasError);
            Assert.Equal(newContent, File.ReadAllBytes(appFile));
        }

        [Fact]
        public async Task DirtyAsync_TruncatedPatch_WithoutFallback_ReportsErrorAndKeepsOriginal()
        {
            var oldContent = Content(32 * 1024, 0x10);
            var newContent = Content(48 * 1024, 0x40);
            var (appFile, patchFile, _) = CreateMismatchedFixture(oldContent, oldContent, newContent);
            byte[] patch = File.ReadAllBytes(patchFile);
            File.WriteAllBytes(patchFile, patch.Take(patch.Length / 3).ToArray());

            var recorder = new ProgressRecorder();
            // Per-file failures now fail the whole apply (reported via progress AND thrown),
            // so callers never mistake a half-new/half-old result for a successful update.
            await Assert.ThrowsAsync<AggregateException>(() => new DiffPipelineBuilder()
                .WithProgress(recorder)
                .Build()
                .DirtyAsync(Path.GetDirectoryName(appFile)!, Path.GetDirectoryName(patchFile)!, recorder));

            Assert.True(recorder.HasError);
            Assert.Equal(oldContent, File.ReadAllBytes(appFile));
        }

        [Fact]
        public async Task DirtyAsync_Fallback_ReceivesRelativePath_WhenInstallPathIsRelative()
        {
            // The relative path handed to the callback is built from a possibly relative install
            // directory ("./app") on every target framework, netstandard2.0 included. The fixture
            // lives under the current directory: a relative path can only be formed between two
            // locations on the same volume, and CI runners keep the workspace and the temp
            // directory on different drives.
            string root = Path.Combine(Environment.CurrentDirectory, $"FallbackRelative_{Guid.NewGuid():N}");
            try
            {
                var oldContent = Content(8192, 0x10);
                var driftedBase = (byte[])oldContent.Clone();
                driftedBase[64] ^= 0xFF;
                var newContent = Content(8208, 0x40);
                // The patch was generated against a drifted base, so applying it hits the base-mismatch fallback.
                var (appFile, patchFile, fullFile) = CreateMismatchedFixture(oldContent, driftedBase, newContent, root);
                string appDir = Path.GetRelativePath(Environment.CurrentDirectory, Path.GetDirectoryName(appFile)!);
                string patchDir = Path.GetRelativePath(Environment.CurrentDirectory, Path.GetDirectoryName(patchFile)!);
                Assert.All(new[] { appDir, patchDir }, p => Assert.False(Path.IsPathRooted(p)));

                string? reportedRelativePath = null;
                var pipeline = new DiffPipelineBuilder()
                    .WithFullFileFallback((relativePath, _) =>
                    {
                        reportedRelativePath = relativePath;
                        return Task.FromResult(fullFile);
                    })
                    .Build();

                await pipeline.DirtyAsync(appDir, patchDir);

                Assert.Equal("app.bin", reportedRelativePath);
                Assert.Equal(newContent, File.ReadAllBytes(appFile));
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { /* ignore */ }
            }
        }

        [Fact]
        public async Task DirtyAsync_BaseMismatch_WithFallback_RestoresFromFullFile()
        {
            var oldContent = Content(8192, 0x10);
            var driftedBase = (byte[])oldContent.Clone();
            driftedBase[64] ^= 0xFF;
            var newContent = Content(8208, 0x40);

            var (appFile, patchFile, fullFile) = CreateMismatchedFixture(oldContent, driftedBase, newContent);
            string appDir = Path.GetDirectoryName(appFile)!;

            int fallbackCalls = 0;
            string? reportedRelativePath = null;
            var pipeline = new DiffPipelineBuilder()
                .WithFullFileFallback((relativePath, ct) =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    reportedRelativePath = relativePath;
                    return Task.FromResult(fullFile);
                })
                .Build();

            await pipeline.DirtyAsync(appDir, Path.GetDirectoryName(patchFile)!);

            Assert.Equal(1, fallbackCalls);
            Assert.Equal("app.bin", reportedRelativePath);
            Assert.Equal(newContent, File.ReadAllBytes(appFile));
        }

        [Fact]
        public async Task DirtyAsync_BaseMismatch_WithFallback_ReturningMissingFile_Propagates()
        {
            var oldContent = Content(4096, 0x20);
            var driftedBase = (byte[])oldContent.Clone();
            driftedBase[10] ^= 0xFF;
            var newContent = Content(4100, 0x50);

            var (appFile, patchFile, _) = CreateMismatchedFixture(oldContent, driftedBase, newContent);
            string appDir = Path.GetDirectoryName(appFile)!;

            var recorder = new ProgressRecorder();
            // The unusable fallback result is recorded per file and surfaces as an aggregate failure.
            var failingPipeline = new DiffPipelineBuilder()
                .WithFullFileFallback((relativePath, ct) => Task.FromResult(Path.Combine(_testDir, "does_not_exist.bin")))
                .WithProgress(recorder)
                .Build();
            await Assert.ThrowsAsync<AggregateException>(() =>
                failingPipeline.DirtyAsync(appDir, Path.GetDirectoryName(patchFile)!));

            Assert.True(recorder.HasError);
            Assert.Equal(oldContent, File.ReadAllBytes(appFile));
        }

        [Fact]
        public async Task DirtyAsync_BaseMismatch_WithoutFallback_KeepsOriginalAndReports()
        {
            var oldContent = Content(4096, 0x30);
            var driftedBase = (byte[])oldContent.Clone();
            driftedBase[20] ^= 0xFF;
            var newContent = Content(4104, 0x60);

            var (appFile, patchFile, fullFile) = CreateMismatchedFixture(oldContent, driftedBase, newContent);
            string appDir = Path.GetDirectoryName(appFile)!;

            var recorder = new ProgressRecorder();
            var pipeline = new DiffPipelineBuilder()
                .WithProgress(recorder)
                .Build();

            // Original kept; the failure is now thrown (aggregated) in addition to progress.
            await Assert.ThrowsAsync<AggregateException>(() =>
                pipeline.DirtyAsync(appDir, Path.GetDirectoryName(patchFile)!));

            Assert.Equal(oldContent, File.ReadAllBytes(appFile));
            Assert.True(recorder.HasError);
        }

        [Fact]
        public async Task DirtyAsync_ValidPatch_FallbackNeverCalled()
        {
            // A correctly matched base must apply the patch normally without touching the fallback.
            string appDir = Path.Combine(_testDir, "app2");
            string patchDir = Path.Combine(_testDir, "patch2");
            Directory.CreateDirectory(appDir);
            Directory.CreateDirectory(patchDir);

            var oldContent = Content(8192, 0x70);
            var newContent = Content(8200, 0x80);
            string appFile = Path.Combine(appDir, "lib.dat");
            string patchFile = Path.Combine(patchDir, "lib.dat.patch");
            File.WriteAllBytes(appFile, oldContent);

            string oldFile = Path.Combine(_testDir, "old2.dat");
            string newFile = Path.Combine(_testDir, "new2.dat");
            File.WriteAllBytes(oldFile, oldContent);
            File.WriteAllBytes(newFile, newContent);
            await new BsdiffDiffer().CleanAsync(oldFile, newFile, patchFile);

            int fallbackCalls = 0;
            var pipeline = new DiffPipelineBuilder()
                .WithFullFileFallback((relativePath, ct) =>
                {
                    Interlocked.Increment(ref fallbackCalls);
                    return Task.FromResult(newFile);
                })
                .Build();

            await pipeline.DirtyAsync(appDir, patchDir);

            Assert.Equal(0, fallbackCalls);
            Assert.Equal(newContent, File.ReadAllBytes(appFile));
        }
    }
}
