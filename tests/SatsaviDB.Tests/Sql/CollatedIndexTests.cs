using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CollatedIndexTests : IDisposable
{
    private static readonly string[] Indexes =
    {
        "CREATE INDEX ct_name ON ct(name)",
        "CREATE INDEX ct_r ON ct(r)",
        "CREATE INDEX ct_b ON ct(b)",
        "CREATE INDEX ct_b_nocase ON ct(b COLLATE NOCASE)",
        "CREATE INDEX ct_name_b ON ct(name, b)",
    };

    private readonly SqliteDifferentialPair _pair = new();

    public CollatedIndexTests()
    {
        _pair.Exec(
            "CREATE TABLE ct(id INTEGER PRIMARY KEY, name TEXT COLLATE NOCASE, r TEXT COLLATE RTRIM, b TEXT)",
            "INSERT INTO ct VALUES (1,'Abc','x ','Abc'),(2,'abc','x','abc'),(3,'ABD','y','ABD'),(4,NULL,NULL,NULL),(5,'b','x  ','b')");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT id FROM ct WHERE name = 'abc' ORDER BY id")]
    [InlineData("SELECT count(*) FROM ct WHERE name = 'abc'")]
    [InlineData("SELECT id FROM ct WHERE name > 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE name = 'abc' AND b = 'Abc' ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE b = 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE b = 'abc' COLLATE NOCASE ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE b COLLATE NOCASE = 'abc' ORDER BY id")]
    [InlineData("SELECT count(*) FROM ct WHERE b COLLATE NOCASE = 'abc'")]
    [InlineData("SELECT id FROM ct WHERE b BETWEEN 'a' COLLATE NOCASE AND 'b' ORDER BY id")]
    [InlineData("SELECT name FROM ct ORDER BY name, id")]
    [InlineData("SELECT name FROM ct WHERE name > 'a' ORDER BY name, id")]
    [InlineData("SELECT b FROM ct ORDER BY b COLLATE NOCASE, id")]
    [InlineData("SELECT b FROM ct ORDER BY b, id")]
    public void CollatedColumnsAndOperands_MatchSqliteWithAndWithoutIndexes(string sql)
    {
        _pair.AssertSameRows(sql);
        _pair.Exec(Indexes);
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT id FROM ct WHERE r = 'x' ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE name IN ('abc', 'b') ORDER BY id")]
    [InlineData("SELECT name, count(*) FROM ct GROUP BY name ORDER BY 1")]
    [InlineData("SELECT DISTINCT name FROM ct ORDER BY 1")]
    public void CreatingCollatedIndexes_DoesNotChangeResults(string sql)
    {
        var before = _pair.QuerySatsavi(sql);
        _pair.Exec(Indexes);
        var after = _pair.QuerySatsavi(sql);
        Assert.True(SqliteDifferentialPair.RowsEqual(before, after), sql);
    }

    [Theory]
    [InlineData("SELECT name, count(*) FROM ct GROUP BY name ORDER BY 1, 2")]
    [InlineData("SELECT r, count(*) FROM ct GROUP BY r ORDER BY 1, 2")]
    [InlineData("SELECT b, count(*) FROM ct GROUP BY b ORDER BY 1, 2")]
    [InlineData("SELECT b COLLATE NOCASE, count(*) FROM ct GROUP BY b COLLATE NOCASE ORDER BY 1, 2")]
    [InlineData("SELECT name, count(*) FROM ct GROUP BY 1 HAVING count(*) > 1")]
    [InlineData("SELECT name, count(*) FROM (SELECT name FROM ct) GROUP BY name ORDER BY 1, 2")]
    [InlineData("SELECT name, group_concat(id) FROM ct GROUP BY name ORDER BY name")]
    [InlineData("SELECT count(DISTINCT name), count(DISTINCT r), count(DISTINCT b), count(DISTINCT b COLLATE NOCASE) FROM ct")]
    [InlineData("SELECT id % 2, count(DISTINCT name) FROM ct GROUP BY id % 2 ORDER BY 1")]
    [InlineData("SELECT min(name), max(name), min(r), max(r), min(b), max(b) FROM ct")]
    [InlineData("SELECT max(b COLLATE NOCASE), min(b COLLATE NOCASE) FROM ct")]
    [InlineData("SELECT id % 2, min(name), max(name) FROM ct GROUP BY id % 2 ORDER BY 1")]
    [InlineData("SELECT id FROM ct WHERE name IN (SELECT b FROM ct WHERE id = 3) ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE b IN (SELECT name FROM ct WHERE id = 2) ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE r IN (SELECT 'x') ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE b COLLATE NOCASE IN (SELECT 'abc') ORDER BY id")]
    [InlineData("SELECT id FROM ct WHERE name NOT IN (SELECT b FROM ct WHERE id = 1) ORDER BY id")]
    public void GroupingDistinctAggregatesAndInSubqueries_UseCollation(string sql)
    {
        _pair.AssertSameRows(sql);
        _pair.Exec(Indexes);
        _pair.AssertSameRows(sql);
    }

    [Fact]
    public void InSubqueryTakesTheSubqueryColumnCollation()
    {
        _pair.AssertSameRows("SELECT id FROM ct WHERE b IN (SELECT 'abc' COLLATE NOCASE) ORDER BY id");
    }

    [Fact]
    public void CollatedIndexes_AreMaintainedAndReportedLikeSqlite()
    {
        _pair.Exec(Indexes);
        _pair.Exec("UPDATE ct SET name = 'ABC' WHERE id = 3", "DELETE FROM ct WHERE id = 1", "INSERT INTO ct VALUES (6, 'aBc', 'x', 'aBc')");
        _pair.AssertIntegrityOk();
        _pair.AssertSameRows("SELECT id FROM ct WHERE name = 'abc' ORDER BY id");
        _pair.AssertSameRows("PRAGMA index_info(ct_name)");
        _pair.AssertSameRows("PRAGMA index_info(ct_b_nocase)");
        _pair.AssertSameRows("PRAGMA index_info(ct_name_b)");
        _pair.Reopen();
        _pair.AssertIntegrityOk();
        _pair.AssertSameRows("SELECT id FROM ct WHERE name = 'abc' ORDER BY id");
        _pair.AssertSameRows("SELECT name FROM ct ORDER BY name, id");
    }
}
