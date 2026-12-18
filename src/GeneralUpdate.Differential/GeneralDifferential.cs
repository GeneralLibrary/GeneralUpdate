using System;
using GeneralUpdate.Differential.Abstractions;
using GeneralUpdate.Differential.Differ;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Unified entry point for the built-in binary differential algorithms. Selects a
    /// <see cref="DifferentialAlgorithm"/> and returns the matching <see cref="IBinaryDiffer"/>
    /// instance; pass the result to the diff pipeline (e.g. <c>DiffPipelineBuilder.UseDiffer</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every algorithm produces the same BSDIFF-compatible patch format with integrity
    /// footer, so patch generation and patch application can pick algorithms independently
    /// without coordinating.
    /// </para>
    /// <para>
    /// Usage example:
    /// <code>
    /// // Pick an algorithm through the factory and hand it to the update pipeline.
    /// var differ = GeneralDifferential.Create(DifferentialAlgorithm.BlockHash);
    /// var pipeline = new DiffPipelineBuilder().UseDiffer(differ).Build();
    /// </code>
    /// </para>
    /// </remarks>
    public static class GeneralDifferential
    {
        private const int DefaultBlockHashBlockSize = 64 * 1024;
        private const int DefaultBlockHashMaxWindowSize = 128 * 1024 * 1024;

        /// <summary>
        /// Creates a differ using the default algorithm (<see cref="DifferentialAlgorithm.Bsdiff"/>).
        /// </summary>
        /// <returns>A new <see cref="IBinaryDiffer"/> instance.</returns>
        public static IBinaryDiffer Create()
            => Create(DifferentialAlgorithm.Bsdiff);

        /// <summary>
        /// Creates a differ for the requested algorithm using that algorithm's default
        /// compression provider and tuning parameters.
        /// </summary>
        /// <param name="algorithm">The differential algorithm to instantiate.</param>
        /// <returns>A new <see cref="IBinaryDiffer"/> instance for the requested algorithm.</returns>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <paramref name="algorithm"/> is not a defined
        /// <see cref="DifferentialAlgorithm"/> value.
        /// </exception>
        public static IBinaryDiffer Create(DifferentialAlgorithm algorithm)
        {
            return algorithm switch
            {
                DifferentialAlgorithm.Bsdiff => new BsdiffDiffer(),
                DifferentialAlgorithm.BlockHash => new BlockHashDiffer(),
#pragma warning disable CS0618 // Compatibility alias for the historical StreamingHdiffDiffer name.
                DifferentialAlgorithm.StreamingHdiff => new StreamingHdiffDiffer(),
#pragma warning restore CS0618
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm,
                    "Unknown differential algorithm."),
            };
        }

        /// <summary>
        /// Creates a differ for the requested algorithm with a custom compression provider.
        /// </summary>
        /// <param name="algorithm">The differential algorithm to instantiate.</param>
        /// <param name="compressionProvider">Compression strategy for patch data. Must not be <c>null</c>.</param>
        /// <returns>A new <see cref="IBinaryDiffer"/> instance for the requested algorithm.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="compressionProvider"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <paramref name="algorithm"/> is not a defined
        /// <see cref="DifferentialAlgorithm"/> value.
        /// </exception>
        public static IBinaryDiffer Create(DifferentialAlgorithm algorithm,
            ICompressionProvider compressionProvider)
        {
            if (compressionProvider is null)
                throw new ArgumentNullException(nameof(compressionProvider));

            return algorithm switch
            {
                DifferentialAlgorithm.Bsdiff => new BsdiffDiffer(compressionProvider),
                DifferentialAlgorithm.BlockHash => new BlockHashDiffer(
                    compressionProvider, DefaultBlockHashBlockSize, DefaultBlockHashMaxWindowSize),
#pragma warning disable CS0618 // Compatibility alias for the historical StreamingHdiffDiffer name.
                DifferentialAlgorithm.StreamingHdiff => new StreamingHdiffDiffer(
                    compressionProvider, DefaultBlockHashBlockSize, DefaultBlockHashMaxWindowSize),
#pragma warning restore CS0618
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm,
                    "Unknown differential algorithm."),
            };
        }

        /// <summary>
        /// Creates a block-hash differ (<see cref="DifferentialAlgorithm.BlockHash"/> or the
        /// legacy <see cref="DifferentialAlgorithm.StreamingHdiff"/> alias) with custom
        /// compression and tuning parameters.
        /// </summary>
        /// <param name="algorithm">
        /// Must be <see cref="DifferentialAlgorithm.BlockHash"/> or
        /// <see cref="DifferentialAlgorithm.StreamingHdiff"/>: block size and window size have
        /// no meaning for the classic suffix-sort algorithm.
        /// </param>
        /// <param name="compressionProvider">Compression strategy for patch data. Must not be <c>null</c>.</param>
        /// <param name="blockSize">Block size for hash indexing (default 64KB).</param>
        /// <param name="maxWindowSize">Maximum memory budget for loading the old file (default 128MB).</param>
        /// <returns>A new <see cref="IBinaryDiffer"/> instance for the requested algorithm.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="compressionProvider"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="NotSupportedException">
        /// Thrown when <paramref name="algorithm"/> is <see cref="DifferentialAlgorithm.Bsdiff"/>.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <paramref name="algorithm"/> is not a defined
        /// <see cref="DifferentialAlgorithm"/> value, or when <paramref name="blockSize"/> or
        /// <paramref name="maxWindowSize"/> is not positive.
        /// </exception>
        public static IBinaryDiffer Create(DifferentialAlgorithm algorithm,
            ICompressionProvider compressionProvider, int blockSize, int maxWindowSize)
        {
            if (compressionProvider is null)
                throw new ArgumentNullException(nameof(compressionProvider));

            return algorithm switch
            {
                DifferentialAlgorithm.BlockHash =>
                    new BlockHashDiffer(compressionProvider, blockSize, maxWindowSize),
#pragma warning disable CS0618 // Compatibility alias for the historical StreamingHdiffDiffer name.
                DifferentialAlgorithm.StreamingHdiff =>
                    new StreamingHdiffDiffer(compressionProvider, blockSize, maxWindowSize),
#pragma warning restore CS0618
                DifferentialAlgorithm.Bsdiff => throw new NotSupportedException(
                    "Block size and window size tuning applies only to the block-hash algorithms " +
                    "(BlockHash / StreamingHdiff); construct BsdiffDiffer directly to customize its compression."),
                _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm,
                    "Unknown differential algorithm."),
            };
        }
    }
}
