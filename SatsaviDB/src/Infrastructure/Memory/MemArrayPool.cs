using System;
using System.Buffers;
using SatsaviDB.Execution;

namespace SatsaviDB.Infrastructure.Memory
{
    internal static class MemArrayPool
    {
        private static readonly ArrayPool<Mem> _pool = ArrayPool<Mem>.Shared;

        public static Mem[] Rent(int minimumLength)
        {
            return _pool.Rent(minimumLength);
        }

        public static void Return(Mem[] array, bool clearBuffer = true)
        {
            if (array == null)
                return;

            if (clearBuffer)
            {
                for (int i = 0; i < array.Length; i++)
                {
                    array[i].Release();
                }
            }

            _pool.Return(array, clearBuffer);
        }

        public static Mem[] CreateCopy(ReadOnlySpan<Mem> source)
        {
            Mem[] array = Rent(source.Length);
            for (int i = 0; i < source.Length; i++)
            {
                array[i] = source[i];
            }
            return array;
        }

        public static Mem[] CreateInitialized(int size)
        {
            Mem[] array = Rent(size);
            for (int i = 0; i < size; i++)
            {
                array[i] = new Mem();
            }
            return array;
        }

        public static RentedMemArray RentRaii(int minimumLength)
        {
            return new RentedMemArray(Rent(minimumLength));
        }

        public struct RentedMemArray : IDisposable
        {
            private Mem[]? _array;

            internal RentedMemArray(Mem[] array)
            {
                _array = array;
            }

            public Mem[] Array => _array ?? System.Array.Empty<Mem>();

            public void Dispose()
            {
                if (_array != null)
                {
                    Return(_array);
                    _array = null;
                }
            }
        }
    }
}

