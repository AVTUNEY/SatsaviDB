using SatsaviDB;
using SatsaviDB.Tests;
using Xunit;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class DebugInsertTest
{
    [Fact]
    public void Insert_370_With_Diagnostics()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        
        for (int i = 0; i < 370; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");

        var finalCount = Scalar(c, "SELECT COUNT(*) FROM t");
        Assert.Equal("370", finalCount);
    }

    [Fact]
    public void Insert_373()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        
        for (int i = 0; i < 373; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");

        var finalCount = Scalar(c, "SELECT COUNT(*) FROM t");
        Assert.Equal("373", finalCount);
    }

    [Fact]
    public void Insert_374_Check()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        
        for (int i = 0; i < 374; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");

        var finalCount = Scalar(c, "SELECT COUNT(*) FROM t");
        Assert.Equal("374", finalCount);
    }

    [Fact]
    public void Insert_374_SelectLimit10()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        
        for (int i = 0; i < 374; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");

        var rows = Query(c, "SELECT * FROM t LIMIT 10");
        Assert.Equal(10, rows.Count);
    }
}