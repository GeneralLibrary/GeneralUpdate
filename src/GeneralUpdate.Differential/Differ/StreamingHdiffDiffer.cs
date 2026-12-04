using System;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Abstractions;

namespace GeneralUpdate.Differential.Differ
{
    /// <summary>
    /// Back-compatibility alias for <see cref="BlockHashDiffer"/> (historical name, which
    /// misleadingly suggested the HDiffPatch algorithm).
    /// </summary>
    [Obsolete("Renamed to BlockHashDiffer; this alias will be removed in a future major version.")]
    public class StreamingHdiffDiffer : BlockHashDiffer
    {
        /// <summary>Initialises a new differ with Deflate compression by default.</summary>
        public StreamingHdiffDiffer()
        {
        }

        /// <summary>Initialises a new differ with custom compression and parameters.</summary>
        public StreamingHdiffDiffer(ICompressionProvider compressionProvider, int blockSize, int maxWindowSize)
            : base(compressionProvider, blockSize, maxWindowSize)
        {
        }
    }
}
