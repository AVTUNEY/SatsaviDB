using SatsaviDB;
using SatsaviDB.Tests;
using Xunit;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class SmallInsertTest
{
    [Fact]
    public void Insert_260_PastSplit()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        for (int i = 0; i < 260; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");
        Assert.Equal("260", Scalar(c, "SELECT COUNT(*) FROM t"));
    }

    [Fact]
    public void Insert_300()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        for (int i = 0; i < 300; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");
        Assert.Equal("300", Scalar(c, "SELECT COUNT(*) FROM t"));
    }

    [Fact]
    public void Insert_400()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        for (int i = 0; i < 400; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");
        Assert.Equal("400", Scalar(c, "SELECT COUNT(*) FROM t"));
    }

    [Fact]
    public void Insert_500()
    {
        using var c = OpenMemory();
        Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
        for (int i = 0; i < 500; i++)
            Exec(c, $"INSERT INTO t(id,v) VALUES ({i},{i})");
        Assert.Equal("500", Scalar(c, "SELECT COUNT(*) FROM t"));
    }
}

