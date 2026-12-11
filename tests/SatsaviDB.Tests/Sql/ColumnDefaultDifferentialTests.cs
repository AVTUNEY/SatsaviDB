using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ColumnDefaultDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public ColumnDefaultDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE d(a INTEGER, b INTEGER DEFAULT 5, c TEXT DEFAULT 'x', r REAL DEFAULT 1.5)",
            "INSERT INTO d VALUES (1, NULL, NULL, NULL)",
            "INSERT INTO d(a) VALUES (2)",
            "INSERT INTO d VALUES (3, 30, 'z', 2.5)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT a, b, c, r, b IS NULL, c IS NULL, r IS NULL FROM d ORDER BY a")]
    [InlineData("SELECT a FROM d WHERE b IS NULL ORDER BY a")]
    [InlineData("SELECT a FROM d WHERE b = 5 ORDER BY a")]
    [InlineData("SELECT a, b FROM d WHERE b > 1 ORDER BY a")]
    [InlineData("SELECT count(b), sum(b), max(c), count(r) FROM d")]
    [InlineData("SELECT b, count(*) FROM d GROUP BY b ORDER BY b")]
    [InlineData("SELECT coalesce(b, -1), ifnull(c, '?') FROM d ORDER BY a")]
    [InlineData("SELECT * FROM d ORDER BY a")]
    public void ExplicitNullInColumnWithDefault_StaysNull(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void ExplicitNullStaysNull_AfterUpdateOfAnotherColumn()
    {
        _db.ExecBoth("UPDATE d SET a = a + 10 WHERE a = 1");
        _db.AssertSameRows("SELECT a, b, c, r FROM d ORDER BY a");
    }

    [Theory]
    [InlineData("SELECT a, b, typeof(b), s, typeof(s), n, typeof(n), x FROM e ORDER BY a")]
    [InlineData("SELECT a FROM e WHERE b = 7 ORDER BY a")]
    [InlineData("SELECT a FROM e WHERE b IS NULL ORDER BY a")]
    [InlineData("SELECT b, count(*) FROM e GROUP BY b ORDER BY b")]
    [InlineData("SELECT * FROM e ORDER BY a")]
    public void AddColumnDefault_AppliesOnlyToRowsWrittenBeforeTheColumnExisted(string sql)
    {
        _db.ExecBoth(
            "CREATE TABLE e(a INTEGER)",
            "INSERT INTO e VALUES (1)",
            "ALTER TABLE e ADD COLUMN b INTEGER DEFAULT 7",
            "ALTER TABLE e ADD COLUMN s TEXT DEFAULT 'q'",
            "ALTER TABLE e ADD COLUMN n INTEGER DEFAULT (-3)",
            "ALTER TABLE e ADD COLUMN x TEXT",
            "INSERT INTO e VALUES (2, NULL, NULL, NULL, NULL)",
            "INSERT INTO e(a) VALUES (3)");
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void OmittedColumns_GetDefaults_ForInsertSelectAndDefaultValues()
    {
        _db.ExecBoth(
            "INSERT INTO d(a) SELECT 9",
            "INSERT INTO d(a, b) SELECT 10, NULL",
            "INSERT INTO d DEFAULT VALUES");
        _db.AssertSameRows("SELECT a, b, c, r FROM d ORDER BY a");
    }

    [Theory]
    [InlineData("SELECT a FROM e WHERE b = 7 ORDER BY a")]
    [InlineData("SELECT a, b FROM e WHERE b IS NULL ORDER BY a")]
    [InlineData("SELECT b FROM e ORDER BY b")]
    public void AddColumnDefault_IsIndexedForOldRows(string sql)
    {
        _db.ExecBoth(
            "CREATE TABLE e(a INTEGER)",
            "INSERT INTO e VALUES (1)",
            "ALTER TABLE e ADD COLUMN b INTEGER DEFAULT 7",
            "INSERT INTO e VALUES (2, NULL)",
            "CREATE INDEX e_b ON e(b)");
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void AddColumnDefault_SurvivesUpdateOfOldRow()
    {
        _db.ExecBoth(
            "CREATE TABLE e(a INTEGER, z INTEGER)",
            "INSERT INTO e VALUES (1, 0)",
            "ALTER TABLE e ADD COLUMN b INTEGER DEFAULT 7",
            "UPDATE e SET a = a + 10, z = 1");
        _db.AssertSameRows("SELECT a, z, b FROM e");
    }
}
