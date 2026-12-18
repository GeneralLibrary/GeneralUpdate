using System;

namespace GeneralUpdate.Differential
{
    /// <summary>
    /// Selects the built-in binary differential algorithm instantiated by
    /// <see cref="GeneralDifferential"/>. All algorithms produce the same BSDIFF-compatible
    /// patch format (with integrity footer), so patches are interchangeable regardless of
    /// which algorithm generated them.
    /// </summary>
    public enum DifferentialAlgorithm
    {
        /// <summary>
        /// Classic BSDIFF 4.0 suffix-sort algorithm (<see cref="Differ.BsdiffDiffer"/>).
        /// Slower patch generation with no file-size limit; the safe universal default.
        /// </summary>
        Bsdiff = 0,

        /// <summary>
        /// FNV-1a block-hash matcher (<see cref="Differ.BlockHashDiffer"/>) emitting standard
        /// BSDIFF40 tuples. Faster patch generation; old-file memory usage is bounded by its
        /// <c>MaxWindowSize</c> (128MB by default).
        /// </summary>
        BlockHash = 1,

        /// <summary>
        /// Legacy alias of <see cref="BlockHash"/>: the historical class
        /// <see cref="Differ.StreamingHdiffDiffer"/> was renamed to
        /// <see cref="Differ.BlockHashDiffer"/>. Kept for source compatibility and will be
        /// removed in a future major version.
        /// </summary>
        [Obsolete("StreamingHdiffDiffer was renamed BlockHashDiffer; use BlockHash instead.")]
        StreamingHdiff = 2,
    }
}
