namespace SatsaviDB.Vdbe;

public sealed class VdbeRegisterPool
{
    private class RegisterArrayPool
    {
        private readonly Stack<Mem[]> _pool = new();
        private readonly int _size;
        private int _rentCount;

        internal RegisterArrayPool(int size) => _size = size;

        internal Mem[] Rent()
        {
            _rentCount++;
            if (_pool.TryPop(out var arr))
                return arr;
            return new Mem[_size];
        }

        internal void Return(Mem[] arr)
        {
            Array.Clear(arr, 0, arr.Length);
            if (_pool.Count < 4) // Keep max 4 arrays per size
                _pool.Push(arr);
        }

        internal int PoolCount => _pool.Count;
        internal int RentCount => _rentCount;
    }

    private readonly Dictionary<int, RegisterArrayPool> _pools = new();
    private readonly object _lock = new();

    internal Mem[] Rent(int size)
    {
        lock (_lock)
        {
            if (!_pools.TryGetValue(size, out var pool))
            {
                pool = new RegisterArrayPool(size);
                _pools[size] = pool;
            }
            return pool.Rent();
        }
    }

    internal void Return(Mem[] arr)
    {
        if (arr == null || arr.Length == 0)
            return;

        lock (_lock)
        {
            if (_pools.TryGetValue(arr.Length, out var pool))
                pool.Return(arr);
        }
    }

    internal Dictionary<int, (int Rents, int Pooled)> GetStats()
    {
        lock (_lock)
        {
            var result = new Dictionary<int, (int, int)>();
            foreach (var kvp in _pools)
                result[kvp.Key] = (kvp.Value.RentCount, kvp.Value.PoolCount);
            return result;
        }
    }

    internal void Clear()
    {
        lock (_lock)
        {
            _pools.Clear();
        }
    }
}
