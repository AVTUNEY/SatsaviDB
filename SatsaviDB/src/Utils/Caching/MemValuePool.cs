using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Utils.Caching;

public static class MemValuePool
{
    private static readonly Stack<Mem> IntPool = new(64);
    private static readonly Stack<Mem> RealPool = new(64);
    private static readonly Stack<Mem> StrPool = new(64);
    private static readonly Stack<Mem> BlobPool = new(16);

    private static readonly object IntLock = new();
    private static readonly object RealLock = new();
    private static readonly object StrLock = new();
    private static readonly object BlobLock = new();

    private const int MaxPoolSize = 128;

    public static Mem RentInt()
    {
        lock (IntLock)
        {
            if (IntPool.TryPop(out var m))
            {
                m.Flags = MemFlags.Null;
                m.N = 0;
                return m;
            }
        }
        return new Mem { Flags = MemFlags.Null };
    }

    public static Mem RentString()
    {
        lock (StrLock)
        {
            if (StrPool.TryPop(out var m))
            {
                m.Flags = MemFlags.Null;
                m.N = 0;
                m.Z = null;
                return m;
            }
        }
        return new Mem { Flags = MemFlags.Null };
    }

    public static Mem RentReal()
    {
        lock (RealLock)
        {
            if (RealPool.TryPop(out var m))
            {
                m.Flags = MemFlags.Null;
                m.N = 0;
                return m;
            }
        }
        return new Mem { Flags = MemFlags.Null };
    }
    
    public static Mem RentBlob()
    {
        lock (BlobLock)
        {
            if (BlobPool.TryPop(out var m))
            {
                m.Flags = MemFlags.Null;
                m.N = 0;
                m.Z = null;
                return m;
            }
        }
        return new Mem { Flags = MemFlags.Null };
    }

    public static void ReturnInt(Mem m)
    {
        m.Z = null;
        m.N = 0;
        m.Flags = MemFlags.Null;

        lock (IntLock)
        {
            if (IntPool.Count < MaxPoolSize)
                IntPool.Push(m);
        }
    }


    public static void ReturnString(Mem m)
    {
        m.Z = null;
        m.N = 0;
        m.Flags = MemFlags.Null;

        lock (StrLock)
        {
            if (StrPool.Count < MaxPoolSize)
                StrPool.Push(m);
        }
    }
    
    public static void ReturnReal(Mem m)
    {
        m.Z = null;
        m.N = 0;
        m.Flags = MemFlags.Null;

        lock (RealLock)
        {
            if (RealPool.Count < MaxPoolSize)
                RealPool.Push(m);
        }
    }

    public static void ReturnBlob(Mem m)
    {
        m.Z = null;
        m.N = 0;
        m.Flags = MemFlags.Null;

        lock (BlobLock)
        {
            if (BlobPool.Count < MaxPoolSize)
                BlobPool.Push(m);
        }
    }
    
    public static (int IntCount, int RealCount, int StrCount, int BlobCount) GetStats()
    {
        int intCount, realCount, strCount, blobCount;

        lock (IntLock) intCount = IntPool.Count;
        lock (RealLock) realCount = RealPool.Count;
        lock (StrLock) strCount = StrPool.Count;
        lock (BlobLock) blobCount = BlobPool.Count;

        return (intCount, realCount, strCount, blobCount);
    }
    
    public static void Clear()
    {
        lock (IntLock) IntPool.Clear();
        lock (RealLock) RealPool.Clear();
        lock (StrLock) StrPool.Clear();
        lock (BlobLock) BlobPool.Clear();
    }
}
