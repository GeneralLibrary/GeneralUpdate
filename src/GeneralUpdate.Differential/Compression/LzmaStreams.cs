using System;
using System.IO;
using System.Threading;
using GeneralUpdate.Differential.Compression;
using GeneralUpdate.Differential.Compression.LZMA;

namespace GeneralUpdate.Differential.Compression
{
    /// <summary>
    /// Stream adapter over the vendored LZMA encoder: buffers all written bytes and compresses
    /// them once on disposal. LZMA matches span arbitrarily far back, so single-pass buffering is
    /// the memory-for-elasticity trade this library makes on the generation side (server); the
    /// apply side (<see cref="LzmaDecoderStream"/>) decodes incrementally.
    /// </summary>
    /// <remarks>
    /// Stream layout (LZMA_ALONE-compatible): 5 property bytes, 8-byte little-endian uncompressed
    /// size, LZMA data terminated by an end marker. Property bytes first are consumed by
    /// <see cref="Encoder.WriteCoderProperties"/>; the size field makes decoding self-describing
    /// and allows cross-verification with standard LZMA tooling.
    /// <para>
    /// The cancellation token passed to the constructor is honoured: compression (which runs inside
    /// <see cref="Dispose(bool)"/>) is checked about every 4 KB of input and is skipped entirely
    /// when the operation was already cancelled, throwing <see cref="OperationCanceledException"/>.
    /// </para>
    /// </remarks>
    internal sealed class LzmaEncoderStream : Stream
    {
        private const int LevelCount = 9;

        // level -> (dictionary size, num fast bytes). The vendored SDK offers BT2/BT4 match finders;
        // BT4 with a small fast-bytes value serves as the fast low level.
        private static readonly int[] DictionaryByLevel =
        {
            1 << 18, 1 << 19, 1 << 20, 1 << 21, 1 << 22, 1 << 23, 1 << 24, 1 << 25, 1 << 26
        };

        private static readonly int[] FastBytesByLevel =
        {
            8, 16, 32, 40, 48, 64, 80, 96, 128
        };

        private readonly Stream _output;
        private readonly bool _leaveOpen;
        private readonly int _level;
        private readonly CancellationToken _cancellationToken;
        private readonly MemoryStream _input = new MemoryStream();
        private bool _finished;

        internal LzmaEncoderStream(Stream output, int level, bool leaveOpen, CancellationToken cancellationToken)
        {
            _output = output ?? throw new ArgumentNullException(nameof(output));
            if (level < 1 || level > LevelCount)
                throw new ArgumentOutOfRangeException(nameof(level), "LZMA level must be within 1..9.");
            _level = level;
            _leaveOpen = leaveOpen;
            _cancellationToken = cancellationToken;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _input.Length;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            // Compression happens once, on disposal; intermediate flushes are no-ops.
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateNotFinished();
            ValidateArgs(buffer, offset, count);
            _input.Write(buffer, offset, count);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing && !_finished)
                {
                    _finished = true;
                    CompressAll();
                }
            }
            finally
            {
                if (!_leaveOpen)
                    _output.Dispose();
                base.Dispose(disposing);
            }
        }

        private void CompressAll()
        {
            // The whole compression runs inside Dispose. Without the checkpoints here and in the
            // progress callback, cancelling the operation would still wait for the entire input
            // to be compressed, and would then publish a patch nobody asked for.
            _cancellationToken.ThrowIfCancellationRequested();

            var encoder = new Encoder();
            var propIds = new[]
            {
                CoderPropID.DictionarySize,
                CoderPropID.NumFastBytes,
                CoderPropID.MatchFinder,
                CoderPropID.PosStateBits,
                CoderPropID.LitContextBits,
                CoderPropID.LitPosBits,
                CoderPropID.EndMarker
            };
            var props = new object[]
            {
                DictionaryByLevel[_level - 1],         // Int32 required by SetCoderProperties
                FastBytesByLevel[_level - 1],
                "BT4",                                 // the strongest match finder in this SDK build
                2,                                     // pb
                3,                                     // lc
                0,                                     // lp
                true                                   // always write the end marker
            };
            encoder.SetCoderProperties(propIds, props);

            // Header: 5 property bytes + 8-byte little-endian uncompressed size. We write -1
            // (unknown) and always emit an end marker — this matches what liblzma's .lzma encoder
            // produces, so any standard tool can decode our streams. Our decoder terminates on the
            // end marker when the size is unknown.
            encoder.WriteCoderProperties(_output);
            WriteInt64LittleEndian(-1, _output);

            _input.Position = 0;
            encoder.Code(_input, _output, _input.Length, _input.Length, new CancellationProgress(_cancellationToken));
            _output.Flush();
        }

        /// <summary>
        /// Turns the encoder's progress callback into a cancellation checkpoint. The SDK reports
        /// progress roughly every 4 KB of input, which bounds the cancellation latency.
        /// </summary>
        private sealed class CancellationProgress : ICodeProgress
        {
            private readonly CancellationToken _cancellationToken;

            internal CancellationProgress(CancellationToken cancellationToken)
            {
                _cancellationToken = cancellationToken;
            }

            public void SetProgress(long inSize, long outSize) => _cancellationToken.ThrowIfCancellationRequested();
        }

        private static void WriteInt64LittleEndian(long value, Stream output)
        {
            var bytes = new byte[8];
            for (int i = 0; i < 8; i++)
                bytes[i] = (byte)((ulong)value >> (8 * i));
            output.Write(bytes, 0, 8);
        }

        private void ValidateNotFinished()
        {
            if (_finished)
                throw new InvalidOperationException("The LZMA encoder stream has already been completed.");
        }

        private static void ValidateArgs(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
        }
    }

    /// <summary>
    /// Incremental stream adapter over the vendored LZMA decoder: reads the 13-byte ALONE header,
    /// then decodes on demand. Managed memory is bounded by the decode chunk buffer plus the
    /// dictionary-sized sliding window (owned by the vendored decoder); no buffering of output.
    /// The cancellation token passed to the constructor is checked before every 64 KB decode chunk.
    /// </summary>
    internal sealed class LzmaDecoderStream : Stream
    {
        private const int HeaderSize = 13;
        private const int ChunkSize = 1 << 16; // 64KB decode chunks
        private const int SlackSize = 512;     // one LZMA match can overshoot the chunk by up to 273 bytes

        private readonly Stream _input;
        private readonly bool _leaveOpen;
        private readonly CancellationToken _cancellationToken;
        private readonly LZMA.Decoder _decoder = new LZMA.Decoder();
        private readonly byte[] _chunkBuffer = new byte[ChunkSize + SlackSize];
        private readonly byte[] _pending = new byte[SlackSize];
        private int _pendingPos;
        private int _pendingLen;
        private bool _begun;
        private bool _finished;

        internal LzmaDecoderStream(Stream input, bool leaveOpen, CancellationToken cancellationToken)
        {
            _input = input ?? throw new ArgumentNullException(nameof(input));
            if (!_input.CanRead)
                throw new ArgumentException("LZMA input stream must be readable.", nameof(input));
            _leaveOpen = leaveOpen;
            _cancellationToken = cancellationToken;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateArgs(buffer, offset, count);
            if (_finished && _pendingLen == 0)
                return 0;

            EnsureBegun();

            int total = 0;

            // Drain any bytes a match overshoot stashed from the previous chunk first.
            while (_pendingLen > 0 && total < count)
            {
                buffer[offset + total++] = _pending[_pendingPos++];
                if (_pendingPos == _pendingLen)
                    _pendingLen = 0;
            }

            while (total < count && !_finished)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                int wanted = Math.Min(count - total, ChunkSize);
                // Wraps _chunkBuffer without copying; write position starts at 0.
                var chunk = new MemoryStream(_chunkBuffer);
                int produced = _decoder.DecodeChunk(chunk, wanted);
                if (produced == 0)
                {
                    _finished = true;
                    break;
                }

                int copied = Math.Min(produced, count - total);
                Buffer.BlockCopy(_chunkBuffer, 0, buffer, offset + total, copied);
                total += copied;

                if (produced > copied)
                {
                    // A single match overshot the caller's request; keep the remainder.
                    _pendingPos = 0;
                    _pendingLen = produced - copied;
                    Buffer.BlockCopy(_chunkBuffer, copied, _pending, 0, _pendingLen);
                }
            }

            return total;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
                _input.Dispose();
            base.Dispose(disposing);
        }

        private void EnsureBegun()
        {
            if (_begun)
                return;
            _begun = true;

            var header = new byte[HeaderSize];
            int read = 0;
            while (read < HeaderSize)
            {
                int n = _input.Read(header, read, HeaderSize - read);
                if (n == 0)
                    throw new EndOfStreamException("LZMA stream is missing its 13-byte header.");
                read += n;
            }

            var properties = new byte[5];
            Buffer.BlockCopy(header, 0, properties, 0, 5);
            long knownSize = 0;
            for (int i = 0; i < 8; i++)
                knownSize |= (long)(ulong)header[5 + i] << (8 * i);
            if (knownSize == -1)
                knownSize = -1; // unknown: rely on the end marker

            _decoder.SetDecoderProperties(properties);
            _decoder.BeginIncrementalDecode(_input, knownSize);
        }

        private static void ValidateArgs(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));
        }
    }
}
