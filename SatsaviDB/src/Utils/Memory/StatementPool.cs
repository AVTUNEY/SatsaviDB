using System;
using System.Collections.Generic;
using System.Threading;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Utils.Memory;

public static class StatementPool
{
    private class PooledStatement
    {
        public SatsaviStatement Statement { get; set; }
        public bool IsInUse { get; set; }

        public PooledStatement(SatsaviDB.Vdbe.Vdbe vdbe)
        {
            Statement = new SatsaviStatement(vdbe);
            IsInUse = false;
        }
    }

    private const int MaxPoolSize = 32;
    private static readonly Stack<PooledStatement> _pool = new();
    private static readonly object _lock = new object();
    private static int _rentCount = 0;
    private static int _returnCount = 0;
    private static int _reusedCount = 0;

    public static SatsaviStatement Rent(SatsaviDB.Vdbe.Vdbe vdbe)
    {
        if (vdbe == null)
            throw new ArgumentNullException(nameof(vdbe));

        lock (_lock)
        {
            _rentCount++;

            if (_pool.Count > 0)
            {
                var pooled = _pool.Pop();
                pooled.IsInUse = true;
                _reusedCount++;
                
                pooled.Statement.Reset();
                return pooled.Statement;
            }
        }

        return new SatsaviStatement(vdbe);
    }

    public static void Return(SatsaviStatement statement)
    {
        if (statement == null)
            return;

        lock (_lock)
        {
            _returnCount++;

            if (_pool.Count >= MaxPoolSize)
            {
                statement.Dispose();
                return;
            }

            statement.Reset();
            var pooled = new PooledStatement(statement.InternalVdbe) { IsInUse = false };
            _pool.Push(pooled);
        }
    }

    public static (int PooledCount, int RentCount, int ReturnCount, int ReusedCount) GetStats()
    {
        lock (_lock)
        {
            return (_pool.Count, _rentCount, _returnCount, _reusedCount);
        }
    }

    public static void Clear()
    {
        lock (_lock)
        {
            while (_pool.Count > 0)
            {
                var pooled = _pool.Pop();
                pooled.Statement.Dispose();
            }
            _rentCount = 0;
            _returnCount = 0;
            _reusedCount = 0;
        }
    }
}
