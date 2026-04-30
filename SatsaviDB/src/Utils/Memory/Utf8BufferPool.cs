using System;
using System.Buffers;
using SatsaviDB.Utils.Codecs;

namespace SatsaviDB.Utils.Memory
{
    public static class Utf8BufferPool
    {
        private static readonly ArrayPool<byte> _pool = ArrayPool<byte>.Shared;
        
        public static byte[] EncodeToPooled(string str)
        {
            if (string.IsNullOrEmpty(str))
                return Array.Empty<byte>();

            int byteCount = Utf8Codec.Utf8.GetByteCount(str);
            byte[] rented = _pool.Rent(byteCount);

            try
            {
                Utf8Codec.Utf8.GetBytes(str, rented);
                byte[] result = new byte[byteCount];
                Array.Copy(rented, result, byteCount);
                return result;
            }
            finally
            {
                _pool.Return(rented);
            }
        }

        public static byte[] EncodeToHybrid(string str)
        {
            if (string.IsNullOrEmpty(str))
                return Array.Empty<byte>();

            int byteCount = Utf8Codec.Utf8.GetByteCount(str);

            if (byteCount <= 256)
            {
                Span<byte> stackBuf = stackalloc byte[256];
                int written = Utf8Codec.Utf8.GetBytes(str, stackBuf);
                byte[] result = new byte[written];
                stackBuf.Slice(0, written).CopyTo(result);
                return result;
            }

            byte[] rented = _pool.Rent(byteCount);
            try
            {
                Utf8Codec.Utf8.GetBytes(str, rented);
                byte[] result = new byte[byteCount];
                Array.Copy(rented, result, byteCount);
                return result;
            }
            finally
            {
                _pool.Return(rented);
            }
        }

        public static int EncodeDirectToBuffer(string str, byte[] buffer)
        {
            if (string.IsNullOrEmpty(str))
                return 0;

            return Utf8Codec.Utf8.GetBytes(str, buffer);
        }

        public static class Concatenation
        {
            public struct ConcatenationBuffer : IDisposable
            {
                private byte[] _buffer;
                private int _position;
                private bool _disposed;

                public ConcatenationBuffer(int estimatedSize)
                {
                    _buffer = _pool.Rent(estimatedSize);
                    _position = 0;
                    _disposed = false;
                }
                
                public bool Append(string str)
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(ConcatenationBuffer));

                    if (string.IsNullOrEmpty(str))
                        return true;

                    int needed = Utf8Codec.Utf8.GetByteCount(str);
                    if (_position + needed > _buffer.Length)
                        return false;

                    Utf8Codec.Utf8.GetBytes(str, _buffer.AsSpan(_position));
                    _position += needed;
                    return true;
                }

                public bool Append(ReadOnlySpan<byte> bytes)
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(ConcatenationBuffer));

                    if (bytes.IsEmpty)
                        return true;

                    if (_position + bytes.Length > _buffer.Length)
                        return false;

                    bytes.CopyTo(_buffer.AsSpan(_position));
                    _position += bytes.Length;
                    return true;
                }
                
                public byte[] GetResult()
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(ConcatenationBuffer));

                    byte[] result = new byte[_position];
                    Array.Copy(_buffer, result, _position);
                    return result;
                }

                public ReadOnlySpan<byte> GetResultSpan()
                {
                    if (_disposed)
                        throw new ObjectDisposedException(nameof(ConcatenationBuffer));

                    return _buffer.AsSpan(0, _position);
                }

                public int Position => _position;
                public int Capacity => _buffer.Length;

                public void Dispose()
                {
                    if (_disposed)
                        return;

                    _pool.Return(_buffer);
                    _buffer = null;
                    _disposed = true;
                }
            }
            
            public static ConcatenationBuffer Create(int estimatedSize = 512)
                => new ConcatenationBuffer(estimatedSize);
        }
    }
}
