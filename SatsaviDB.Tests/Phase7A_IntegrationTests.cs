using System;
using System.Diagnostics;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase7A_IntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase7A_IntegrationTests()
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
    public void Integration_PoolReuse_AcrossManyOperations()
    {
        MemValuePool.Clear();

        // Simulate many WHERE clause evaluations reusing pool items
        for (int op = 0; op < 1000; op++)
        {
            var m1 = MemValuePool.RentInt();
            var m2 = MemValuePool.RentInt();
            
            // Use the values
            m1.I = op;
            m2.I = op * 2;
            
            // Return to pool
            MemValuePool.ReturnInt(m1);
            MemValuePool.ReturnInt(m2);
        }

        var (int_count, _, _, _) = MemValuePool.GetStats();
        // Should have some items remaining in pool for next operations
        Assert.True(int_count > 0, "Pool should retain items for reuse");
    }

    [Fact]
    public void Integration_ComplexExpression_Pooling()
    {
        MemValuePool.Clear();

        // Complex WHERE: (a > 10) AND (b < 100) OR (c == "test")
        var a = MemValuePool.RentInt();
        a.I = 42;
        a.Flags = MemFlags.Int;

        var b = MemValuePool.RentInt();
        b.I = 50;
        b.Flags = MemFlags.Int;

        var c = MemValuePool.RentString();
        c.Z = System.Text.Encoding.UTF8.GetBytes("test");
        c.N = 4;
        c.Flags = MemFlags.Str;

        // Evaluate conditions
        bool cond1 = a.I > 10;
        bool cond2 = b.I < 100;
        bool cond3 = c.N == 4;

        bool result = (cond1 && cond2) || cond3;
        Assert.True(result);

        // Return to pool
        MemValuePool.ReturnInt(a);
        MemValuePool.ReturnInt(b);
        MemValuePool.ReturnString(c);

        var (int_count, _, str_count, _) = MemValuePool.GetStats();
        Assert.Equal(2, int_count);
        Assert.Equal(1, str_count);
    }

    [Fact]
    public void Integration_SelectWithWhere_Pooling()
    {
        // Simulate SELECT * FROM t WHERE x > 10
        MemValuePool.Clear();

        int matchCount = 0;
        for (int row = 0; row < 100; row++)
        {
            var x = MemValuePool.RentInt();
            x.I = row;
            x.Flags = MemFlags.Int;

            var threshold = MemValuePool.RentInt();
            threshold.I = 10;
            threshold.Flags = MemFlags.Int;

            if (x.I > threshold.I)
                matchCount++;

            MemValuePool.ReturnInt(x);
            MemValuePool.ReturnInt(threshold);
        }

        Assert.Equal(89, matchCount);  // 11..99 = 89 rows

        var (int_count, _, _, _) = MemValuePool.GetStats();
        Assert.True(int_count > 0, "Pool should retain some integers for reuse");
    }

    [Fact]
    public void Integration_MultiTypePooling()
    {
        MemValuePool.Clear();

        // Rent different types
        for (int i = 0; i < 50; i++)
        {
            var m_int = MemValuePool.RentInt();
            m_int.I = i;
            m_int.Flags = MemFlags.Int;

            var m_real = MemValuePool.RentReal();
            m_real.R = i * 1.5;
            m_real.Flags = MemFlags.Real;

            var m_str = MemValuePool.RentString();
            m_str.Z = System.Text.Encoding.UTF8.GetBytes($"value_{i}");
            m_str.N = m_str.Z.Length;
            m_str.Flags = MemFlags.Str;

            MemValuePool.ReturnInt(m_int);
            MemValuePool.ReturnReal(m_real);
            MemValuePool.ReturnString(m_str);
        }

        var (int_count, real_count, str_count, _) = MemValuePool.GetStats();

        // All types should have pooled items
        Assert.True(int_count > 0);
        Assert.True(real_count > 0);
        Assert.True(str_count > 0);
    }

    [Fact]
    public void Integration_BulkDelete_WithPooling()
    {
        // Simulate DELETE FROM t WHERE status = 'deleted'
        MemValuePool.Clear();

        int deleted = 0;
        for (int id = 1; id <= 100; id++)
        {
            var status = MemValuePool.RentString();
            status.Z = (id % 3 == 0) ? 
                System.Text.Encoding.UTF8.GetBytes("deleted") :
                System.Text.Encoding.UTF8.GetBytes("active");
            status.N = status.Z.Length;
            status.Flags = MemFlags.Str;

            if (status.Z[0] == (byte)'d')  // 'd' for "deleted"
                deleted++;

            MemValuePool.ReturnString(status);
        }

        Assert.Equal(33, deleted);  // 33 rows where id % 3 == 0 (3,6,9,...,99)

        var (_, _, str_count, _) = MemValuePool.GetStats();
        Assert.True(str_count > 0, "String pool should be reusing allocations");
    }

    [Fact]
    public void Integration_PoolCapacity_Management()
    {
        MemValuePool.Clear();

        // Rent and return more than capacity
        for (int i = 0; i < 500; i++)
        {
            var m = MemValuePool.RentInt();
            MemValuePool.ReturnInt(m);
        }

        var (count, _, _, _) = MemValuePool.GetStats();
        // Should not exceed max pool size
        Assert.True(count <= 130, $"Pool size {count} should not exceed ~130");
    }
}
