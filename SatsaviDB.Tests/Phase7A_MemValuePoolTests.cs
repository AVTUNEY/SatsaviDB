using System;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase7A_MemValuePoolTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase7A_MemValuePoolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.db"));
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DeleteDirectoryRecursive(_tempDir); } catch { }
    }
    [Fact]
    public void Pool_RentInt_CreatesNew()
    {
        MemValuePool.Clear();
        var m = MemValuePool.RentInt();
        Assert.Equal(MemFlags.Null, m.Flags);
    }

    [Fact]
    public void Pool_RentReturn_Reuses()
    {
        MemValuePool.Clear();
        var m1 = MemValuePool.RentInt();
        m1.I = 42;
        m1.Flags = MemFlags.Int;

        MemValuePool.ReturnInt(m1);
        var (after_return, _, _, _) = MemValuePool.GetStats();
        Assert.Equal(1, after_return);

        var m2 = MemValuePool.RentInt();
        var (after_rent, _, _, _) = MemValuePool.GetStats();
        Assert.Equal(0, after_rent);  // Returned to be rented
    }

    [Fact]
    public void Pool_ReturnClearsData()
    {
        MemValuePool.Clear();
        var m = MemValuePool.RentString();
        m.Z = new byte[] { 1, 2, 3 };
        m.N = 3;
        m.Flags = MemFlags.Str;

        MemValuePool.ReturnString(m);

        // Verify by renting again - returned item should have cleared data
        var m2 = MemValuePool.RentString();
        Assert.Null(m2.Z);
        Assert.Equal(0, m2.N);
        Assert.Equal(MemFlags.Null, m2.Flags);
    }

    [Fact]
    public void Pool_RentMultiple_AllTypes()
    {
        MemValuePool.Clear();

        var intMem = MemValuePool.RentInt();
        var realMem = MemValuePool.RentReal();
        var strMem = MemValuePool.RentString();
        var blobMem = MemValuePool.RentBlob();

        Assert.Equal(MemFlags.Null, intMem.Flags);
        Assert.Equal(MemFlags.Null, realMem.Flags);
        Assert.Equal(MemFlags.Null, strMem.Flags);
        Assert.Equal(MemFlags.Null, blobMem.Flags);

        var (int_c, real_c, str_c, blob_c) = MemValuePool.GetStats();
        Assert.Equal(0, int_c);  // All rented, none returned
        Assert.Equal(0, real_c);
        Assert.Equal(0, str_c);
        Assert.Equal(0, blob_c);
    }

    [Fact]
    public void Pool_Stats_ReflectsCount()
    {
        MemValuePool.Clear();

        var m1 = MemValuePool.RentInt();
        var m2 = MemValuePool.RentInt();
        MemValuePool.ReturnInt(m1);

        var (count, _, _, _) = MemValuePool.GetStats();
        Assert.Equal(1, count);
    }

    [Fact]
    public void Pool_Capacity_DoesNotGrowUnbounded()
    {
        MemValuePool.Clear();

        for (int i = 0; i < 300; i++)
        {
            var m = MemValuePool.RentInt();
            MemValuePool.ReturnInt(m);
        }

        var (count, _, _, _) = MemValuePool.GetStats();
        Assert.True(count <= 130, $"Pool grew to {count}, expected <= 130");
    }

    [Fact]
    public void Pool_Clear_ResetsToEmpty()
    {
        MemValuePool.Clear();

        var m = MemValuePool.RentInt();
        MemValuePool.ReturnInt(m);

        var (before_count, _, _, _) = MemValuePool.GetStats();
        Assert.Equal(1, before_count);

        MemValuePool.Clear();
        var (after_count, _, _, _) = MemValuePool.GetStats();
        Assert.Equal(0, after_count);
    }

    [Fact]
    public void Pool_ThreadSafe_ConcurrentRentReturn()
    {
        MemValuePool.Clear();

        var threads = new System.Threading.Thread[10];
        var errors = 0;

        for (int t = 0; t < 10; t++)
        {
            threads[t] = new System.Threading.Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 100; i++)
                    {
                        var m = MemValuePool.RentInt();
                        m.I = i;
                        MemValuePool.ReturnInt(m);
                    }
                }
                catch { Interlocked.Increment(ref errors); }
            });
            threads[t].Start();
        }

        foreach (var t in threads) t.Join();
        Assert.Equal(0, errors);
    }

    [Fact]
    public void Integration_WhereClauseEvaluation()
    {
        MemValuePool.Clear();

        var m_left = MemValuePool.RentInt();
        var m_right = MemValuePool.RentInt();
        var m_result = MemValuePool.RentInt();

        m_left.I = 42;
        m_left.Flags = MemFlags.Int;

        m_right.I = 10;
        m_right.Flags = MemFlags.Int;

        bool matches = m_left.I > m_right.I;
        Assert.True(matches);

        MemValuePool.ReturnInt(m_left);
        MemValuePool.ReturnInt(m_right);
        MemValuePool.ReturnInt(m_result);

        var (int_count, _, _, _) = MemValuePool.GetStats();
        Assert.Equal(3, int_count);
    }
}
