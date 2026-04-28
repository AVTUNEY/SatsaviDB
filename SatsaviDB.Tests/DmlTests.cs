using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class InsertSelectTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public InsertSelectTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'Alice', 30)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (2, 'Bob', 25)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (3, 'Charlie', 35)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (4, 'Diana', 28)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (5, 'Eve', 22)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SelectIdColumn()
        => Assert.Equal(["1", "2", "3", "4", "5"], DbHelper.Column(_conn, "SELECT id FROM users"));

    [Fact]
    public void SelectNameColumn()
        => Assert.Equal(["Alice", "Bob", "Charlie", "Diana", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users"));

    [Fact]
    public void SelectAgeColumn()
        => Assert.Equal(["30", "25", "35", "28", "22"], DbHelper.Column(_conn, "SELECT age FROM users"));

    [Fact]
    public void ExprUpperName()
        => Assert.Equal(["ALICE", "BOB", "CHARLIE", "DIANA", "EVE"], DbHelper.Column(_conn, "SELECT upper(name) FROM users"));

    [Fact]
    public void ExprAgePlusOne()
        => Assert.Equal(["31", "26", "36", "29", "23"], DbHelper.Column(_conn, "SELECT age+1 FROM users"));

    [Fact]
    public void ExprLengthName()
        => Assert.Equal(["5", "3", "7", "5", "3"], DbHelper.Column(_conn, "SELECT length(name) FROM users"));

    [Fact] public void AggCount() => Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT count(*) FROM users"));
    [Fact] public void AggSum() => Assert.Equal("140", DbHelper.Scalar(_conn, "SELECT sum(age) FROM users"));
    [Fact] public void AggAvg() => Assert.Equal("28", DbHelper.Scalar(_conn, "SELECT avg(age) FROM users"));
    [Fact] public void AggMin() => Assert.Equal("22", DbHelper.Scalar(_conn, "SELECT min(age) FROM users"));
    [Fact] public void AggMax() => Assert.Equal("35", DbHelper.Scalar(_conn, "SELECT max(age) FROM users"));
    [Fact]
    public void AggFilterCount()
        => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT count(*) FILTER (WHERE age >= 28) FROM users"));
    [Fact]
    public void AggFilterSum()
        => Assert.Equal("93", DbHelper.Scalar(_conn, "SELECT sum(age) FILTER (WHERE age >= 28) FROM users"));
    [Fact]
    public void AggFilterMultiCol()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT count(*), count(*) FILTER (WHERE age >= 28) FROM users";
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("5", rdr.GetValue(0)?.ToString());
        Assert.Equal("3", rdr.GetValue(1)?.ToString());
    }

    [Fact]
    public void WhereEquality()
        => Assert.Equal(["Charlie"], DbHelper.Column(_conn, "SELECT name FROM users WHERE id = 3"));

    [Fact]
    public void WhereGreaterThan()
        => Assert.Equal(["Alice", "Charlie", "Diana"], DbHelper.Column(_conn, "SELECT name FROM users WHERE age > 25"));

    [Fact]
    public void WhereBetween()
        => Assert.Equal(["Alice", "Bob", "Diana"], DbHelper.Column(_conn, "SELECT name FROM users WHERE age BETWEEN 25 AND 30"));

    [Fact]
    public void WhereCountFiltered()
        => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT count(*) FROM users WHERE age > 25"));

    [Fact]
    public void LimitTwo()
        => Assert.Equal(["Alice", "Bob"], DbHelper.Column(_conn, "SELECT name FROM users LIMIT 2"));

    [Fact]
    public void LimitOffset()
        => Assert.Equal(["Charlie", "Diana", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users LIMIT 3 OFFSET 2"));

    [Fact]
    public void OffsetOnly()
        => Assert.Equal(["Eve"], DbHelper.Column(_conn, "SELECT name FROM users LIMIT 10 OFFSET 4"));

    [Fact]
    public void LimitZero()
        => Assert.Empty(DbHelper.Column(_conn, "SELECT name FROM users LIMIT 0"));

    [Fact]
    public void OrderByAgeAsc()
        => Assert.Equal(["Eve", "Bob", "Diana", "Alice", "Charlie"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY age"));

    [Fact]
    public void OrderByAgeDesc()
        => Assert.Equal(["Charlie", "Alice", "Diana", "Bob", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY age DESC"));

    [Fact]
    public void OrderByName()
        => Assert.Equal(["Alice", "Bob", "Charlie", "Diana", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY name"));

    [Fact]
    public void OrderByWithLimit()
        => Assert.Equal(["Eve", "Bob", "Diana"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY age LIMIT 3"));

    [Fact]
    public void BindSingleParam()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM users WHERE id = ?1";
        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = 3 });
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("Charlie", rdr.GetValue(0)?.ToString());
    }

    [Fact]
    public void BindRangeParams()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM users WHERE age > ?1 AND age < ?2";
        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = 24 });
        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = 32 });
        var rows = new List<string>();
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read()) rows.Add(rdr.GetValue(0)?.ToString() ?? "");
        Assert.Equal(["Alice", "Bob", "Diana"], rows);
    }

    [Fact]
    public void InsertSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE nums (v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO nums SELECT age FROM users WHERE age > 28");
        Assert.Equal(["30", "35"], DbHelper.Column(_conn, "SELECT v FROM nums"));
    }

    [Fact]
    public void CteBasic()
        => Assert.Equal(["Bob", "Eve"],
            DbHelper.Column(_conn, "WITH young AS (SELECT name FROM users WHERE age < 28) SELECT name FROM young"));
}
