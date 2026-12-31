using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Differ
{
    /// <summary>
    /// Runs alone: these tests measure wall-clock latency, which says nothing while other test
    /// classes saturate the CPU of a small CI runner — and the timer callbacks that request
    /// cancellation are themselves delayed when no thread-pool thread is free.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public class CancellationCollection
    {
        public const string Name = "Cancellation latency";
    }

    /// <summary>
    /// Acceptance tests for cancellation: a cancelled diff/patch must surface
    /// <see cref="OperationCanceledException"/> promptly (bounded latency budget), not after the
    /// full computation completes.
    /// </summary>
    [Collection(CancellationCollection.Name)]
    public class CancellationTests : IDisposable
    {
        private readonly string _testDir;

        public CancellationTests()
        {
            _testDir = Path.Combine(Path.GetTempPath(), $"CancelTest_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_testDir, true); } catch { /* ignore */ }
        }

        /// <summary>4MB of mixed-content data: heavy enough that suffix sorting takes seconds, so an
        /// unobserved cancellation would only surface long after the request.</summary>
        private static byte[] CreateLargeData(int size, int seed)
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

        [Fact]
        public async Task CleanAsync_CancelledMidRun_ThrowsWithinBudget()
        {
            string oldPath = Path.Combine(_testDir, "old.bin");
            string newPath = Path.Combine(_testDir, "new.bin");
            string patchPath = Path.Combine(_testDir, "p.patch");
            File.WriteAllBytes(oldPath, CreateLargeData(4 * 1024 * 1024, 1));
            File.WriteAllBytes(newPath, CreateLargeData(4 * 1024 * 1024, 2));

            using var cts = new CancellationTokenSource(200); // cancel long before the diff completes
            var differ = new BsdiffDiffer();
            var stopwatch = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => differ.CleanAsync(oldPath, newPath, patchPath, cts.Token));

            stopwatch.Stop();
            // 10s budget: healthy checkpoints cancel within a few hundred milliseconds; the
            // budget only has to stay far below "the full 4-8MB diff ran to completion".
            // 3s was proven too tight on CI, where sibling test DLLs saturate the runner's
            // CPU (the collection's DisableParallelization cannot span processes).
            Assert.True(stopwatch.ElapsedMilliseconds < 10_000,
                $"Cancellation observed after {stopwatch.ElapsedMilliseconds}ms — checkpoints are too coarse.");
            Assert.False(File.Exists(patchPath) && new FileInfo(patchPath).Length > 0);
        }

        [Fact]
        public async Task CleanAsync_StreamDiffer_CancelledMidRun_ThrowsWithinBudget()
        {
            string oldPath = Path.Combine(_testDir, "old.bin");
            string newPath = Path.Combine(_testDir, "new.bin");
            string patchPath = Path.Combine(_testDir, "p.patch");
            File.WriteAllBytes(oldPath, CreateLargeData(8 * 1024 * 1024, 3));
            File.WriteAllBytes(newPath, CreateLargeData(8 * 1024 * 1024, 4));

            using var cts = new CancellationTokenSource(200);
            var differ = new BlockHashDiffer();
            var stopwatch = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => differ.CleanAsync(oldPath, newPath, patchPath, cts.Token));

            stopwatch.Stop();
            // 10s budget: healthy checkpoints cancel within a few hundred milliseconds; the
            // budget only has to stay far below "the full 4-8MB diff ran to completion".
            // 3s was proven too tight on CI, where sibling test DLLs saturate the runner's
            // CPU (the collection's DisableParallelization cannot span processes).
            Assert.True(stopwatch.ElapsedMilliseconds < 10_000,
                $"Cancellation observed after {stopwatch.ElapsedMilliseconds}ms — checkpoints are too coarse.");
        }

        [Fact]
        public async Task DirtyAsync_PreCancelled_ThrowsImmediately()
        {
            var differ = new BsdiffDiffer();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => differ.DirtyAsync("a", "b", "c", new CancellationToken(canceled: true)));
        }

        [Fact]
        public async Task DirtyAsync_CancelledMidRun_ThrowsWithinBudget()
        {
            // Build a real patch with enough control tuples that cancellation lands mid-apply.
            string oldPath = Path.Combine(_testDir, "old.bin");
            string newPath = Path.Combine(_testDir, "new.bin");
            string patchPath = Path.Combine(_testDir, "p.patch");
            string outPath = Path.Combine(_testDir, "out.bin");
            File.WriteAllBytes(oldPath, CreateLargeData(4 * 1024 * 1024, 5));
            File.WriteAllBytes(newPath, CreateLargeData(4 * 1024 * 1024, 6));
            await new BsdiffDiffer().CleanAsync(oldPath, newPath, patchPath);

            using var cts = new CancellationTokenSource(100);
            var differ = new BsdiffDiffer();
            var stopwatch = Stopwatch.StartNew();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => differ.DirtyAsync(oldPath, outPath, patchPath, cts.Token));

            stopwatch.Stop();
            // 10s budget: healthy checkpoints cancel within a few hundred milliseconds; the
            // budget only has to stay far below "the full 4-8MB diff ran to completion".
            // 3s was proven too tight on CI, where sibling test DLLs saturate the runner's
            // CPU (the collection's DisableParallelization cannot span processes).
            Assert.True(stopwatch.ElapsedMilliseconds < 10_000,
                $"Cancellation observed after {stopwatch.ElapsedMilliseconds}ms — checkpoints are too coarse.");
        }
    }
}
