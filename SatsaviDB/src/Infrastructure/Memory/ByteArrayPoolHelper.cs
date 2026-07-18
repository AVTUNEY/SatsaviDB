using System;
using System.Buffers;

namespace SatsaviDB.Infrastructure.Memory
{
    internal sealed class ByteArrayPoolHelper : IDisposable
    {
        private byte[]? _buffer;
        private int _length;
        private bool _disposed;

        public ByteArrayPoolHelper(int minLength)
        {
            _buffer = ArrayPool<byte>.Shared.Rent(minLength);
            _length = minLength;
        }

        public byte[] Buffer
        {
            get
            {
                if (_disposed) throw new ObjectDisposedException(nameof(ByteArrayPoolHelper));
                return _buffer!;
            }
        }

        public int Length => _length;
        public Span<byte> Span => _buffer.AsSpan(0, _length);

        public void Dispose()
        {
            if (_disposed) return;
            if (_buffer != null)
            {
                ArrayPool<byte>.Shared.Return(_buffer, clearArray: false);
                _buffer = null;
            }
            _disposed = true;
        }
    }
}

