using System;

namespace GeneralUpdate.Differential.Abstractions
{
    /// <summary>
    /// Tuning parameters for the LZMA compression provider.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="Level"/> is the primary knob (1–9, default 3): higher levels trade compression
    /// time and memory for smaller patches. The mapping is: dictionary size 256KB×2^(level−1),
    /// fast bytes 8/16/32/40/48/64/80/96/128, match finder HC4 at level 1 and BT4 above.
    /// Literal/position parameters (lc/lp/pb) use the standard 3/0/2 on every level.
    /// </para>
    /// <para>
    /// The values are encoded into the 5-byte header written into each LZMA stream, so a decoder
    /// never needs to know the producer's settings.
    /// </para>
    /// </remarks>
    public sealed class LzmaProperties
    {
        /// <summary>Default configuration: <see cref="Level"/> 3 (balanced, ~1MB dictionary).</summary>
        public static LzmaProperties Default => new LzmaProperties();

        /// <summary>Compression level 1–9; 3 is the default. Higher is smaller but slower.</summary>
        public int Level { get; set; } = 3;

        /// <summary>Validates the parameter invariants.</summary>
        internal void Validate()
        {
            if (Level < 1 || Level > 9)
                throw new ArgumentOutOfRangeException(nameof(Level), "LZMA level must be within 1..9.");
        }
    }
}
