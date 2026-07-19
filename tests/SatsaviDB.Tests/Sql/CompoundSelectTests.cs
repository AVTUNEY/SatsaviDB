using System;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class CompoundSelectTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public CompoundSelectTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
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
    public void UnionAll_Then_Union_DedupsCorrectly()
    {

        var rows = DbHelper.Column(_conn, "SELECT 1 UNION ALL SELECT 1 UNION SELECT 2");
        Assert.Equal(2, rows.Count);
        Assert.Contains("1", rows);
        Assert.Contains("2", rows);
    }

    [Fact]
    public void UnionAll_Then_Union_RemovesDuplicatesFromLeft()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 2 UNION SELECT 3");

        Assert.Equal(3, rows.Count);
        Assert.Contains("1", rows);
        Assert.Contains("2", rows);
        Assert.Contains("3", rows);
    }

    [Fact]
    public void Union_DeduplicatesBasicCase()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 UNION SELECT 1 UNION SELECT 2");
        Assert.Equal(2, rows.Count);
        Assert.Contains("1", rows);
        Assert.Contains("2", rows);
    }



    [Fact]
    public void CompoundSelect_OrderBy_Ascending()
    {
        var rows = DbHelper.Column(_conn, "SELECT 3 UNION ALL SELECT 1 UNION ALL SELECT 2 ORDER BY 1");
        Assert.Equal(new List<string> { "1", "2", "3" }, rows);
    }

    [Fact]
    public void CompoundSelect_OrderBy_Descending()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 UNION ALL SELECT 2 ORDER BY 1 DESC");
        Assert.Equal(new List<string> { "2", "1" }, rows);
    }

    [Fact]
    public void CompoundSelect_Union_OrderBy()
    {

        var rows = DbHelper.Column(_conn, "SELECT 3 UNION SELECT 1 UNION SELECT 2 ORDER BY 1 ASC");
        Assert.Equal(new List<string> { "1", "2", "3" }, rows);
    }



    [Fact]
    public void CompoundSelect_Limit()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 LIMIT 2");
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void CompoundSelect_OrderBy_Limit()
    {
        var rows = DbHelper.Column(_conn, "SELECT 3 UNION ALL SELECT 1 UNION ALL SELECT 2 ORDER BY 1 LIMIT 2");
        Assert.Equal(new List<string> { "1", "2" }, rows);
    }

    [Fact]
    public void CompoundSelect_OrderBy_Offset()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 ORDER BY 1 LIMIT 10 OFFSET 1");
        Assert.Equal(new List<string> { "2", "3" }, rows);
    }

    [Fact]
    public void CompoundSelect_Union_Deduplicates_MultiColumnRows()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT a || ':' || b FROM (" +
            "SELECT 1 AS a, 'x' AS b " +
            "UNION SELECT 1, 'x' " +
            "UNION SELECT 2, 'y'" +
            ") ORDER BY 1");

        Assert.Equal(new List<string> { "1:x", "2:y" }, rows);
    }

    [Fact]
    public void CompoundSelect_Intersect_And_Except_Work_For_MultiColumnRows()
    {
        var intersectRows = DbHelper.Column(_conn,
            "SELECT a || ':' || b FROM (" +
            "SELECT 1 AS a, 'x' AS b " +
            "UNION ALL SELECT 2, 'y' " +
            "INTERSECT SELECT 2, 'y'" +
            ") ORDER BY 1");
        Assert.Equal(new List<string> { "2:y" }, intersectRows);

        var exceptRows = DbHelper.Column(_conn,
            "SELECT a || ':' || b FROM (" +
            "SELECT 1 AS a, 'x' AS b " +
            "UNION ALL SELECT 2, 'y' " +
            "EXCEPT SELECT 2, 'y'" +
            ") ORDER BY 1");
        Assert.Equal(new List<string> { "1:x" }, exceptRows);
    }

    [Fact]
    public void CompoundSelect_ExactEqualityDistinguishesRowsWithSameNumericFingerprint()
    {
        const long first = 9_007_199_254_740_992L;
        const long second = 9_007_199_254_740_993L;

        Assert.Equal("2", DbHelper.Scalar(_conn,
            $"SELECT COUNT(*) FROM (SELECT {first} AS v UNION SELECT {second})"));
        Assert.Equal("0", DbHelper.Scalar(_conn,
            $"SELECT COUNT(*) FROM (SELECT {first} AS v INTERSECT SELECT {second})"));
        Assert.Equal(first.ToString(), DbHelper.Scalar(_conn,
            $"SELECT v FROM (SELECT {first} AS v EXCEPT SELECT {second})"));
    }

    [Fact]
    public void CompoundSelect_NumericallyEqualIntegerAndRealDeduplicate()
    {
        Assert.Equal("1", DbHelper.Scalar(_conn,
            "SELECT COUNT(*) FROM (SELECT 1 AS v UNION SELECT 1.0)"));
    }

    [Fact]
    public void HashGroupAgg_NumericallyEqualIntegerAndRealShareAGroup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE mixed_group(id INTEGER PRIMARY KEY, v BLOB)");
        DbHelper.Exec(_conn, "INSERT INTO mixed_group VALUES (1, 1), (2, 1.0)");

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT v, COUNT(*) FROM mixed_group GROUP BY v", col: 1);
        Assert.Contains("GroupAggStep", opcodes);
        var groups = DbHelper.Query(_conn,
            "SELECT v, COUNT(*) AS n FROM mixed_group GROUP BY v");
        Assert.Single(groups);
        Assert.Equal("2", groups[0][1]);
    }

    [Fact]
    public void CompoundSelect_Intersect_UsesIndexedLeftSideWithRowidRange()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 1, 10), (2, 1, 20), (3, 2, 30), (10, 0, 40), (11, 3, 50)");
        DbHelper.Exec(_conn, "INSERT INTO lookup VALUES (0), (1), (2), (4)");

        var rows = DbHelper.Column(_conn,
            "SELECT category FROM bench WHERE id < 5 INTERSECT SELECT category FROM lookup WHERE category < 4");

        Assert.Equal(new List<string> { "1", "2" }, rows);
    }

    [Fact]
    public void CompoundSelect_Except_UsesIndexedLeftSideWithRowidRange()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 1, 10), (2, 1, 20), (3, 2, 30), (4, 3, 40), (10, 4, 50)");
        DbHelper.Exec(_conn, "INSERT INTO lookup VALUES (1), (2), (4)");

        var rows = DbHelper.Column(_conn,
            "SELECT category FROM bench WHERE id < 5 EXCEPT SELECT category FROM lookup WHERE category < 3");

        Assert.Equal(new List<string> { "3" }, rows);
        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category FROM bench WHERE id < 5 EXCEPT SELECT category FROM lookup WHERE category < 3",
            col: 1);
        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("SubQueryEval", opcodes);
        Assert.DoesNotContain("OpenEphemeral", opcodes);
    }

    [Fact]
    public void CompoundSelect_Union_UsesIndexedProjectionWithRowidRange()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 1, 10), (2, 1, 20), (3, 2, 30), (10, 4, 40)");
        DbHelper.Exec(_conn, "INSERT INTO lookup VALUES (2), (3)");

        var rows = DbHelper.Column(_conn,
            "SELECT category FROM bench WHERE id < 5 UNION SELECT category FROM lookup");

        Assert.Equal(new List<string> { "1", "2", "3" }, rows);
        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category FROM bench WHERE id < 5 UNION SELECT category FROM lookup",
            col: 1);
        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("SubQueryEval", opcodes);
        Assert.DoesNotContain("OpenEphemeral", opcodes);
    }
}

public class InsertOrIgnoreUniqueTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public InsertOrIgnoreUniqueTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, val TEXT UNIQUE)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'a')");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void InsertOrIgnore_SecondaryUnique_Conflict_IsIgnored()
    {

        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t (id, val) VALUES (2, 'a')");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM t");
        Assert.Equal("1", count);
    }

    [Fact]
    public void InsertOrIgnore_SecondaryUnique_NoConflict_Inserts()
    {

        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t (id, val) VALUES (2, 'b')");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM t");
        Assert.Equal("2", count);
    }

    [Fact]
    public void InsertOrIgnore_PrimaryKey_Conflict_IsIgnored()
    {
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t (id, val) VALUES (1, 'new')");
        var val = DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id = 1");
        Assert.Equal("a", val);
    }

    [Fact]
    public void InsertOrIgnore_NoPk_UniqueOnly_Conflict_IsIgnored()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u (x TEXT UNIQUE)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES ('hello')");
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO u VALUES ('hello')");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM u");
        Assert.Equal("1", count);
    }

    [Fact]
    public void InsertOrIgnore_NoPk_UniqueOnly_NoConflict_Inserts()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u (x TEXT UNIQUE)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES ('hello')");
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO u VALUES ('world')");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM u");
        Assert.Equal("2", count);
    }
}
