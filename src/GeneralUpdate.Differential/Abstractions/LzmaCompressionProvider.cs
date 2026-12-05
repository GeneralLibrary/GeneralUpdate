using System;
using System.IO;
using System.Threading;
using GeneralUpdate.Differential.Compression;

namespace GeneralUpdate.Differential.Abstractions
{
    /// <summary>
    /// LZMA compression provider over the vendored public-domain LZMA SDK implementation
    /// (<c>Compression/Lzma/</c>). Format version byte: 0x03.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Positioning: LZMA is the bandwidth-first choice — the best compression ratio of the built-in
    /// providers at the cost of slower decompression (tens of MB/s). For fast decompression use
    /// <see cref="BrotliCompressionProvider"/> (net8.0+) or <see cref="DeflateCompressionProvider"/>.
    /// </para>
    /// <para>
    /// Available on every target framework (the implementation is vendored managed source, not a
    /// BCL type). Decompression is incremental; compression buffers the input stream until disposal.
    /// </para>
    /// </remarks>
    public sealed class LzmaCompressionProvider : ICompressionProvider
    {
        private readonly LzmaProperties _properties;

        /// <summary>
        /// Initialises a new LZMA compression provider with default properties (level 3).
        /// </summary>
        public LzmaCompressionProvider()
            : this(LzmaProperties.Default)
        {
        }

        /// <summary>
        /// Initialises a new LZMA compression provider with the specified properties.
        /// </summary>
        /// <param name="properties">Tuning parameters (level etc.). Must not be <c>null</c>.</param>
        public LzmaCompressionProvider(LzmaProperties properties)
        {
            _properties = properties ?? throw new ArgumentNullException(nameof(properties));
            _properties.Validate();
        }

        /// <inheritdoc/>
        /// <remarks>0x03; reserved slot per the patch format contract.</remarks>
        public byte FormatVersion => 0x03;

        /// <inheritdoc/>
        /// <remarks>
        /// The stream honours <paramref name="cancellationToken"/>: while buffering, and about
        /// every 4 KB of input during the compression that runs on disposal (which is skipped
        /// entirely, throwing <see cref="OperationCanceledException"/>, when already cancelled).
        /// </remarks>
        public Stream CreateCompressStream(Stream output, CancellationToken cancellationToken = default)
        {
            return new LzmaEncoderStream(output, _properties.Level, leaveOpen: true, cancellationToken);
        }

        /// <inheritdoc/>
        /// <remarks>The stream checks <paramref name="cancellationToken"/> before every 64 KB decode chunk.</remarks>
        public Stream CreateDecompressStream(Stream input, CancellationToken cancellationToken = default)
        {
            return new LzmaDecoderStream(input, leaveOpen: true, cancellationToken);
        }
    }
}
