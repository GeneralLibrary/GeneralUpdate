using System;
using System.IO;

namespace GeneralUpdate.Differential.Formats
{
    /// <summary>
    /// A read-only window over a seekable base stream: presents bytes
    /// [<paramref name="offset"/>, <paramref name="offset"/> + <paramref name="length"/>) as an
    /// independent stream starting at position 0. Used to expose bundle entries without copying.
    /// </summary>
    /// <remarks>
    /// Each window keeps its own position, but windows over the same base stream share that
    /// stream's single file pointer. Passing the base stream's <paramref name="gate"/> therefore
    /// makes every seek-and-read pair atomic with respect to the other windows, so entries can be
    /// consumed concurrently without one read returning another's bytes. A single window is not
    /// safe for concurrent use.
    /// </remarks>
    internal sealed class PartialStream : Stream
    {
        private readonly Stream _baseStream;
        private readonly object? _gate;
        private readonly long _offset;
        private readonly long _length;
        private long _position;

        public PartialStream(Stream baseStream, long offset, long length, object? gate = null)
        {
            _baseStream = baseStream ?? throw new ArgumentNullException(nameof(baseStream));
            _offset = offset;
            _length = length;
            _gate = gate;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length)
                    throw new ArgumentOutOfRangeException(nameof(value));
                _position = value;
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0 || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));

            long remaining = _length - _position;
            if (remaining <= 0)
                return 0;
            if (count > remaining)
                count = (int)remaining;

            int read;
            lock (Gate())
            {
                _baseStream.Seek(_offset + _position, SeekOrigin.Begin);
                read = _baseStream.Read(buffer, offset, count);
            }
            _position += read;
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            Position = target;
            return _position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private object Gate() => _gate ?? _baseStream;
    }
}
