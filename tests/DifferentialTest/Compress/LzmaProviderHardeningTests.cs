using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeneralUpdate.Differential.Abstractions;
using Xunit;

namespace DifferentialTest.Compress
{
    /// <summary>
    /// Contract tests for the LZMA provider beyond round-trips: the compression stream works on
    /// forward-only outputs (no Position/Length/Seek) and honours its cancellation token on both
    /// the compression and the decompression side.
    /// </summary>
    public class LzmaProviderHardeningTests
    {
        private static byte[] RandomData(int size, int seed)
        {
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            return data;
        }

        private static byte[] Decompress(byte[] compressed)
        {
            using var input = new MemoryStream(compressed);
            using var decoder = new LzmaCompressionProvider().CreateDecompressStream(input);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int read;
            while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
                output.Write(buffer, 0, read);
            return output.ToArray();
        }

        /// <summary>A write-only, forward-only sink — the shape of a network stream.</summary>
        private sealed class NonSeekableOutput : Stream
        {
            private readonly MemoryStream _inner = new MemoryStream();

            public byte[] ToArray() => _inner.ToArray();

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        [Fact]
        public void Compress_ToForwardOnlyOutput_RoundTrips()
        {
            var data = RandomData(256 * 1024, 3);
            var sink = new NonSeekableOutput();

            using (var encoder = new LzmaCompressionProvider().CreateCompressStream(sink))
            {
                encoder.Write(data, 0, data.Length);
            }

            Assert.Equal(data, Decompress(sink.ToArray()));
        }

        [Fact]
        public async Task Compress_CancelledBeforeDisposal_ThrowsWithoutCompressing()
        {
            var data = RandomData(64 * 1024, 5);
            var output = new MemoryStream();
            var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            var encoder = new LzmaCompressionProvider().CreateCompressStream(output, cancellation.Token);
            encoder.Write(data, 0, data.Length); // buffering is cheap and does not observe the token

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => encoder.DisposeAsync().AsTask());
            Assert.Equal(0, output.Length); // nothing half-compressed was pushed downstream
        }

        [Fact]
        public void Compress_CancelledWhileCompressing_StopsPromptly()
        {
            // Incompressible data keeps the encoder (level 9) busy for seconds. The token is
            // cancelled from inside the output stream as soon as the encoder has produced 4 KB,
            // i.e. deterministically in the middle of the compression: no timer, no dependence on
            // a free thread-pool thread, and no seconds of CPU time spent by the test suite.
            var data = RandomData(4 * 1024 * 1024, 7);
            var cancellation = new CancellationTokenSource();
            var provider = new LzmaCompressionProvider(new LzmaProperties { Level = 9 });

            var encoder = provider.CreateCompressStream(
                new CancelAfterBytesWritten(4096, cancellation), cancellation.Token);
            encoder.Write(data, 0, data.Length);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            Assert.ThrowsAny<OperationCanceledException>(() => encoder.Dispose());
            Assert.True(cancellation.IsCancellationRequested);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5),
                $"compression did not stop promptly after cancellation ({clock.Elapsed.TotalSeconds:F1}s)");
        }

        /// <summary>Cancels a token once a given number of bytes has been written to it.</summary>
        private sealed class CancelAfterBytesWritten : MemoryStream
        {
            private readonly int _threshold;
            private readonly CancellationTokenSource _cancellation;
            private long _written;

            public CancelAfterBytesWritten(int threshold, CancellationTokenSource cancellation)
            {
                _threshold = threshold;
                _cancellation = cancellation;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                base.Write(buffer, offset, count);
                CancelOnceBusy(count);
            }

            public override void WriteByte(byte value)
            {
                base.WriteByte(value);
                CancelOnceBusy(1);
            }

            private void CancelOnceBusy(int justWritten)
            {
                _written += justWritten;
                if (_written >= _threshold && !_cancellation.IsCancellationRequested)
                    _cancellation.Cancel();
            }
        }

        [Fact]
        public void Decompress_CancelledToken_IsObserved()
        {
            var data = RandomData(64 * 1024, 9);
            var output = new MemoryStream();
            using (var encoder = new LzmaCompressionProvider().CreateCompressStream(output))
            {
                encoder.Write(data, 0, data.Length);
            }
            byte[] compressed = output.ToArray(); // the encoder compresses on disposal
            Assert.Equal(data, Decompress(compressed)); // sanity: the fixture itself is valid

            var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            using var input = new MemoryStream(compressed);
            using var decoder = new LzmaCompressionProvider().CreateDecompressStream(input, cancellation.Token);

            Assert.ThrowsAny<OperationCanceledException>(() => decoder.Read(new byte[16], 0, 16));
        }
    }
}
