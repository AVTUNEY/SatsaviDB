using SatsaviDB;
using Xunit;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class BulkInsertTests
{
    [Fact]
    public void Insert_5000_RowsThenCount()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, s TEXT)");
        Exec(c, "BEGIN");
        for (int i = 0; i < 5000; i++)
            Exec(c, $"INSERT INTO t(id,v,s) VALUES ({i},{i},'row_{i}')");
        Exec(c, "COMMIT");
        Assert.Equal("5000", Scalar(c, "SELECT COUNT(*) FROM t"));
        Assert.Equal("4999", Scalar(c, "SELECT MAX(id) FROM t"));
        Assert.Equal("0", Scalar(c, "SELECT MIN(id) FROM t"));
    }

    [Fact]
    public void Insert_2000_ScanIntegrity()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        for (int i = 0; i < 2000; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i}, {i * 2})");

        long sum = 0;
        var col = Column(c, "SELECT v FROM t ORDER BY id");
        Assert.Equal(2000, col.Count);
        for (int i = 0; i < 2000; i++)
            sum += long.Parse(col[i]);
        Assert.Equal(2000L * 1999L, sum);
    }

    [Fact]
    public void Insert_1500_RandomKeys()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, s TEXT)");
        var rng = new System.Random(42);
        var keys = new System.Collections.Generic.HashSet<int>();
        while (keys.Count < 1500) keys.Add(rng.Next(1, 1_000_000));
        foreach (var k in keys)
            Exec(c, $"INSERT INTO t(id,s) VALUES ({k},'k_{k}')");
        Assert.Equal("1500", Scalar(c, "SELECT COUNT(*) FROM t"));
    }
}

