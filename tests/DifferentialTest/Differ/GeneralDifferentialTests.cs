using System;
using System.IO;
using System.Threading.Tasks;
using GeneralUpdate.Differential;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Differ;
using Xunit;

namespace DifferentialTest.Binary
{
    /// <summary>
    /// Contains test cases for the GeneralDifferential factory.
    /// Verifies algorithm selection, argument validation, and that factory-created differs
    /// round-trip files correctly (Clean + Dirty).
    /// </summary>
    public class GeneralDifferentialTests : IDisposable
    {
        private readonly string _testDirectory;

        public GeneralDifferentialTests()
        {
            _testDirectory = Path.Combine(Path.GetTempPath(), $"DifferentialTest_{Guid.NewGuid()}");
            Directory.CreateDirectory(_testDirectory);
        }

        public void Dispose()
        {
            if (Directory.Exists(_testDirectory))
            {
                Directory.Delete(_testDirectory, true);
            }
        }

        #region Algorithm Selection Tests

        /// <summary>
        /// Tests that the parameterless Create returns the default algorithm (Bsdiff).
        /// </summary>
        [Fact]
        public void Create_WithoutArguments_ReturnsDefaultBsdiffDiffer()
        {
            var differ = GeneralDifferential.Create();
            Assert.IsType<BsdiffDiffer>(differ);
        }

        /// <summary>
        /// Tests that Bsdiff maps to BsdiffDiffer.
        /// </summary>
        [Fact]
        public void Create_WithBsdiff_ReturnsBsdiffDiffer()
        {
            var differ = GeneralDifferential.Create(DifferentialAlgorithm.Bsdiff);
            Assert.IsType<BsdiffDiffer>(differ);
        }

        /// <summary>
        /// Tests that BlockHash maps to BlockHashDiffer.
        /// </summary>
        [Fact]
        public void Create_WithBlockHash_ReturnsBlockHashDiffer()
        {
            var differ = GeneralDifferential.Create(DifferentialAlgorithm.BlockHash);
            Assert.IsType<BlockHashDiffer>(differ);
        }

        /// <summary>
        /// Tests that the legacy StreamingHdiff alias maps to StreamingHdiffDiffer.
        /// </summary>
        [Fact]
        public void Create_WithStreamingHdiff_ReturnsStreamingHdiffDiffer()
        {
#pragma warning disable CS0618 // Testing the legacy alias explicitly.
            var differ = GeneralDifferential.Create(DifferentialAlgorithm.StreamingHdiff);
#pragma warning restore CS0618
            Assert.IsType<StreamingHdiffDiffer>(differ);
        }

        #endregion

        #region Argument Validation Tests

        /// <summary>
        /// Tests that an undefined algorithm value is rejected.
        /// </summary>
        [Fact]
        public void Create_WithUnknownAlgorithm_ThrowsArgumentOutOfRangeException()
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                () => GeneralDifferential.Create((DifferentialAlgorithm)99));
        }

        /// <summary>
        /// Tests that an undefined algorithm value is rejected when a compression provider is given.
        /// </summary>
        [Fact]
        public void Create_WithUnknownAlgorithmAndProvider_ThrowsArgumentOutOfRangeException()
        {
            Assert.Throws<ArgumentOutOfRangeException>(
                () => GeneralDifferential.Create((DifferentialAlgorithm)99, new DeflateCompressionProvider()));
        }

        /// <summary>
        /// Tests that a null compression provider is rejected.
        /// </summary>
        [Fact]
        public void Create_WithNullCompressionProvider_ThrowsArgumentNullException()
        {
            Assert.Throws<ArgumentNullException>(
                () => GeneralDifferential.Create(DifferentialAlgorithm.BlockHash, null!));
        }

        /// <summary>
        /// Tests that block size tuning is rejected for the classic Bsdiff algorithm.
        /// </summary>
        [Fact]
        public void Create_BsdiffWithBlockSizeTuning_ThrowsNotSupportedException()
        {
            Assert.Throws<NotSupportedException>(
                () => GeneralDifferential.Create(
                    DifferentialAlgorithm.Bsdiff, new DeflateCompressionProvider(),
                    64 * 1024, 128 * 1024 * 1024));
        }

        #endregion

        #region Round-Trip Tests

        /// <summary>
        /// Tests that a factory-created BlockHash differ with Deflate compression round-trips.
        /// </summary>
        [Fact]
        public async Task Create_BlockHashWithDeflateProvider_RoundTrips()
        {
            var differ = GeneralDifferential.Create(
                DifferentialAlgorithm.BlockHash, new DeflateCompressionProvider());
            await AssertRoundTripsAsync(differ, "blockhash_deflate");
        }

        /// <summary>
        /// Tests that a factory-created BlockHash differ with custom tuning round-trips.
        /// </summary>
        [Fact]
        public async Task Create_BlockHashWithCustomTuning_RoundTrips()
        {
            var differ = GeneralDifferential.Create(
                DifferentialAlgorithm.BlockHash, new BZip2CompressionProvider(),
                32 * 1024, 64 * 1024 * 1024);
            await AssertRoundTripsAsync(differ, "blockhash_tuned");
        }

        /// <summary>
        /// Tests that the legacy StreamingHdiff alias with full tuning round-trips.
        /// </summary>
        [Fact]
        public async Task Create_StreamingHdiffAlias_RoundTrips()
        {
#pragma warning disable CS0618 // Testing the legacy alias explicitly.
            var differ = GeneralDifferential.Create(
                DifferentialAlgorithm.StreamingHdiff, new DeflateCompressionProvider(),
                32 * 1024, 64 * 1024 * 1024);
#pragma warning restore CS0618
            await AssertRoundTripsAsync(differ, "streaminghdiff");
        }

        /// <summary>
        /// Tests that the default factory product (Bsdiff) round-trips.
        /// </summary>
        [Fact]
        public async Task Create_DefaultDiffer_RoundTrips()
        {
            var differ = GeneralDifferential.Create();
            await AssertRoundTripsAsync(differ, "default_bsdiff");
        }

        /// <summary>
        /// Generates a deterministic old/new file pair, patches old→new (Clean) and applies
        /// the patch back onto the old file (Dirty); the result must match the new file byte-for-byte.
        /// </summary>
        private async Task AssertRoundTripsAsync(IBinaryDiffer differ, string testName)
        {
            // Arrange
            var oldPath = Path.Combine(_testDirectory, $"{testName}_old.bin");
            var newPath = Path.Combine(_testDirectory, $"{testName}_new.bin");
            var patchPath = Path.Combine(_testDirectory, $"{testName}.patch");
            var resultPath = Path.Combine(_testDirectory, $"{testName}_result.bin");

            var oldData = new byte[64 * 1024];
            var newData = new byte[64 * 1024 + 512];
            new Random(42).NextBytes(oldData);
            Buffer.BlockCopy(oldData, 0, newData, 0, oldData.Length); // shared prefix → meaningful patch
            var tail = new byte[512];
            new Random(7).NextBytes(tail);
            Buffer.BlockCopy(tail, 0, newData, oldData.Length, tail.Length);

            File.WriteAllBytes(oldPath, oldData);
            File.WriteAllBytes(newPath, newData);

            // Act
            await differ.CleanAsync(oldPath, newPath, patchPath);
            await differ.DirtyAsync(oldPath, resultPath, patchPath);

            // Assert
            Assert.True(File.Exists(patchPath), "Patch file should be created");
            Assert.True(new FileInfo(patchPath).Length > 0, "Patch file should not be empty");
            Assert.Equal(newData, File.ReadAllBytes(resultPath));
        }

        #endregion
    }
}
