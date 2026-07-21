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
    [ThreadStatic]
    private static SatsaviStatement? _threadStatement;
    private static int _pooledCount = 0;
    private static int _rentCount = 0;
    private static int _returnCount = 0;
    private static int _reusedCount = 0;

    public static SatsaviStatement Rent(SatsaviDB.Execution.Vdbe vdbe)
    {
        if (vdbe == null)
            throw new ArgumentNullException(nameof(vdbe));

        Interlocked.Increment(ref _rentCount);

        var threadStatement = _threadStatement;
        if (threadStatement != null)
        {
            _threadStatement = null;
            Interlocked.Decrement(ref _pooledCount);
            Interlocked.Increment(ref _reusedCount);
            threadStatement.Rebind(vdbe);
            return threadStatement;
        }

        lock (_lock)
        {
            if (_pool.Count > 0)
            {
                var statement = _pool.Pop();
                Interlocked.Decrement(ref _pooledCount);
                Interlocked.Increment(ref _reusedCount);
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

        Interlocked.Increment(ref _returnCount);
        statement.PrepareForPoolStorage();

        if (_threadStatement == null)
        {
            _threadStatement = statement;
            Interlocked.Increment(ref _pooledCount);
            return;
        }

        lock (_lock)
        {
            if (_pool.Count >= MaxPoolSize)
            {
                statement.Dispose();
                return;
            }

            _pool.Push(statement);
            Interlocked.Increment(ref _pooledCount);
        }
    }

    public static (int PooledCount, int RentCount, int ReturnCount, int ReusedCount) GetStats()
    {
        lock (_lock)
        {
            return (Volatile.Read(ref _pooledCount),
                Volatile.Read(ref _rentCount),
                Volatile.Read(ref _returnCount),
                Volatile.Read(ref _reusedCount));
        }
    }

    public static void Clear()
    {
        var threadStatement = _threadStatement;
        if (threadStatement != null)
        {
            _threadStatement = null;
            threadStatement.Dispose();
        }

        lock (_lock)
        {
            while (_pool.Count > 0)
            {
                var statement = _pool.Pop();
                statement.Dispose();
            }
            Volatile.Write(ref _pooledCount, 0);
            Volatile.Write(ref _rentCount, 0);
            Volatile.Write(ref _returnCount, 0);
            Volatile.Write(ref _reusedCount, 0);
        }
    }
}
