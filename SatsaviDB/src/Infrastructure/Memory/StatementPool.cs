using System;
using System.Collections.Generic;
using System.Threading;
using SatsaviDB.Execution;

namespace SatsaviDB.Infrastructure.Memory;

internal static class StatementPool
{
    private const int MaxPoolSize = 32;
    private static readonly Stack<SatsaviStatement> _pool = new();
    private static readonly object _lock = new object();
    private static int _rentCount = 0;
    private static int _returnCount = 0;
    private static int _reusedCount = 0;

    public static SatsaviStatement Rent(SatsaviDB.Execution.Vdbe vdbe)
    {
        if (vdbe == null)
            throw new ArgumentNullException(nameof(vdbe));

        lock (_lock)
        {
            _rentCount++;

            if (_pool.Count > 0)
            {
                var statement = _pool.Pop();
                _reusedCount++;
                statement.Rebind(vdbe);
                return statement;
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

            statement.PrepareForPoolStorage();
            _pool.Push(statement);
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
                var statement = _pool.Pop();
                statement.Dispose();
            }
            _rentCount = 0;
            _returnCount = 0;
            _reusedCount = 0;
        }
    }
}
