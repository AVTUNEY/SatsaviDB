using System.Collections.Concurrent;
using SatsaviDB.Functions;

namespace SatsaviDB.Vdbe;

public static class AggregateContextPool
{
    private const int MaxPoolSize = 512;
    private static readonly ConcurrentStack<SatsaviAggContext> Pool = new();
    private static int _pooledCount;

    public static SatsaviAggContext Rent()
    {
        if (Pool.TryPop(out var context))
        {
            Interlocked.Decrement(ref _pooledCount);
            context.UserData = null;
            context.ArgCount = 0;
            return context;
        }

        return new SatsaviAggContext();
    }

    public static void Return(SatsaviAggContext? context)
    {
        if (context == null)
            return;

        context.UserData = null;
        context.ArgCount = 0;

        if (Volatile.Read(ref _pooledCount) >= MaxPoolSize)
            return;

        Pool.Push(context);
        Interlocked.Increment(ref _pooledCount);
    }

    public static int PooledCount => Volatile.Read(ref _pooledCount);

    public static void Clear()
    {
        while (Pool.TryPop(out _)) { }
        Volatile.Write(ref _pooledCount, 0);
    }
}
