using System;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class CoreGapProbeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public CoreGapProbeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void StrictTable_RejectsWrongType()
    {
        DbHelper.Exec(_conn, "CREATE TABLE s(id INTEGER, name TEXT) STRICT");
        DbHelper.Exec(_conn, "INSERT INTO s VALUES(1,'hello')");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO s VALUES('bad', 1)"));
    }

    [Fact]
    public void WithoutRowId_BasicQuery()
    {
        DbHelper.Exec(_conn, "CREATE TABLE wr(k TEXT PRIMARY KEY, v INT) WITHOUT ROWID");
        DbHelper.Exec(_conn, "INSERT INTO wr VALUES('a',1),('b',2)");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT v FROM wr WHERE k='b'"));
    }

    [Fact]
    public void Lag_WithOffset()
    {
        DbHelper.Exec(_conn, "CREATE TABLE n(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO n VALUES(1,10),(2,20),(3,30)");
        var r = DbHelper.Column(_conn, "SELECT LAG(v,1) OVER (ORDER BY id) FROM n");
        Assert.Equal(new[] { "null", "10", "20" }, r);
    }

    [Fact]
    public void WindowRowsBetween_SumPreceding()
    {
        DbHelper.Exec(_conn, "CREATE TABLE wt(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO wt VALUES(1,1),(2,2),(3,3),(4,4)");
        var r = DbHelper.Column(_conn, "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM wt");
        Assert.Equal(new[] { "1", "3", "5", "7" }, r);
    }

    [Fact]
    public void FullOuterJoin_AllRows_WithNulls()
    {
        DbHelper.Exec(_conn, "CREATE TABLE fa(id INT, v TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE fb(id INT, w TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO fa VALUES(1,'a'),(2,'b')");
        DbHelper.Exec(_conn, "INSERT INTO fb VALUES(2,'x'),(3,'y')");
        var r = DbHelper.Column(_conn,
            "SELECT COALESCE(fa.id, fb.id) FROM fa FULL OUTER JOIN fb ON fa.id=fb.id ORDER BY 1");
        Assert.Equal(new[] { "1", "2", "3" }, r);
    }

    [Fact]
    public void ExplainQueryPlan_Runs()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ep(id INT, v INT)");
        var r = DbHelper.Column(_conn, "EXPLAIN QUERY PLAN SELECT * FROM ep WHERE id=1");
        Assert.NotEmpty(r);
    }

    [Fact]
    public void DateFunc_BasicDate()
    {
        var r = DbHelper.Scalar(_conn, "SELECT date('2024-01-15')");
        Assert.Equal("2024-01-15", r);
    }

    [Fact]
    public void DateFunc_AddDays()
    {
        var r = DbHelper.Scalar(_conn, "SELECT date('2024-01-15', '+1 day')");
        Assert.Equal("2024-01-16", r);
    }

    [Fact]
    public void Strftime_YearMonth()
    {
        var r = DbHelper.Scalar(_conn, "SELECT strftime('%Y-%m', '2024-03-15')");
        Assert.Equal("2024-03", r);
    }

    [Fact]
    public void AlterTable_DropColumn()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INT, b TEXT, c REAL)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'x',1.5)");
        DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN b");
        var cols = DbHelper.Column(_conn, "PRAGMA table_info(t)");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM pragma_table_info('t')"));
    }

    [Fact]
    public void AlterTable_RenameColumn()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t2(a INT, b TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t2 VALUES(1,'hello')");
        DbHelper.Exec(_conn, "ALTER TABLE t2 RENAME COLUMN b TO name");
        Assert.Equal("hello", DbHelper.Scalar(_conn, "SELECT name FROM t2 WHERE a=1"));
    }

    [Fact]
    public void GenerateSeries_Basic()
    {
        var r = DbHelper.Column(_conn, "SELECT value FROM generate_series(1,5)");
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, r);
    }

    [Fact]
    public void MultipleUpdateColumns()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u(a INT, b INT, c INT)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES(1,2,3)");
        DbHelper.Exec(_conn, "UPDATE u SET b=20, c=30 WHERE a=1");
        Assert.Equal("20", DbHelper.Scalar(_conn, "SELECT b FROM u"));
        Assert.Equal("30", DbHelper.Scalar(_conn, "SELECT c FROM u"));
    }

    [Fact]
    public void InsertOrReplace_OnPkConflict()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ir(id INT PRIMARY KEY, v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO ir VALUES(1,'old')");
        DbHelper.Exec(_conn, "INSERT OR REPLACE INTO ir VALUES(1,'new')");
        Assert.Equal("new", DbHelper.Scalar(_conn, "SELECT v FROM ir WHERE id=1"));
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM ir"));
    }

    [Fact]
    public void SubselectInUpdate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE base(id INT, v INT)");
        DbHelper.Exec(_conn, "CREATE TABLE ref(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO base VALUES(1,0)");
        DbHelper.Exec(_conn, "INSERT INTO ref VALUES(1,99)");
        DbHelper.Exec(_conn, "UPDATE base SET v = (SELECT v FROM ref WHERE ref.id=base.id)");
        Assert.Equal("99", DbHelper.Scalar(_conn, "SELECT v FROM base WHERE id=1"));
    }
}

