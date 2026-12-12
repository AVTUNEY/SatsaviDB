using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class NumericOrderAndCompoundDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _pair = new();

    public NumericOrderAndCompoundDifferentialTests()
    {
        _pair.Exec(
            "CREATE TABLE big(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO big VALUES (1, 9223372036854775807), (2, 9223372036854775806), (3, 9.2233720368547758e18), " +
            "(4, 9007199254740993), (5, 9007199254740992.0), (6, -9223372036854775808), (7, -9.2233720368547758e18)",
            "CREATE TABLE u1(a)",
            "INSERT INTO u1 VALUES (3), (1), (2), (1.0), ('b'), ('a')",
            "CREATE TABLE g(k, v)",
            "INSERT INTO g VALUES (1, 'c'), (1, 'a'), (1, 'b'), (2, 'z'), (2, 'y')",
            "CREATE TABLE p(id INTEGER PRIMARY KEY, name)",
            "CREATE TABLE c(cid INTEGER PRIMARY KEY, pid, label)",
            "CREATE TABLE n(a, b)",
            "INSERT INTO p VALUES (10, 'p10'), (20, 'p20')",
            "INSERT INTO c VALUES (1, 10, 'a'), (2, 20, 'b')",
            "INSERT INTO n VALUES ('x', 1), ('y', 2)");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT 9223372036854775807 = 9.2233720368547758e18, 9223372036854775807 < 9.2233720368547758e18, 9007199254740993 > 9007199254740992.0, 9007199254740993 = 9007199254740992.0")]
    [InlineData("SELECT max(v), min(v) FROM big")]
    [InlineData("SELECT max(v), min(v) FROM big WHERE id > 0")]
    [InlineData("SELECT id % 2, max(v), min(v) FROM big GROUP BY id % 2 ORDER BY 1")]
    [InlineData("SELECT id FROM big ORDER BY v, id")]
    [InlineData("SELECT id FROM big ORDER BY v DESC, id LIMIT 3")]
    [InlineData("SELECT id FROM big WHERE v > 9223372036854775806 ORDER BY id")]
    [InlineData("SELECT id FROM big WHERE v >= 9.2233720368547758e18 ORDER BY id")]
    [InlineData("SELECT id FROM big WHERE v = 9007199254740992 ORDER BY id")]
    [InlineData("SELECT id FROM big WHERE v IN (9007199254740992, 1) ORDER BY id")]
    [InlineData("SELECT count(DISTINCT v) FROM big")]
    public void IntegerAndRealCompareExactly_WithAndWithoutIndex(string sql)
    {
        _pair.AssertSameRows(sql);
        _pair.Exec("CREATE INDEX big_v ON big(v)");
        _pair.AssertSameRows(sql);
        _pair.AssertIntegrityOk();
    }

    [Theory]
    [InlineData("SELECT DISTINCT v FROM big ORDER BY 1")]
    [InlineData("SELECT v, count(*) FROM big GROUP BY v ORDER BY 1")]
    [InlineData("SELECT v FROM big ORDER BY v")]
    public void IntegerAndRealCompareExactly_WithoutIndex(string sql)
    {
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT 12 UNION SELECT 12.0")]
    [InlineData("SELECT 12.0 UNION SELECT 12")]
    [InlineData("SELECT 12 UNION SELECT 12.0 UNION SELECT 12")]
    [InlineData("SELECT 12 INTERSECT SELECT 12.0")]
    [InlineData("SELECT 12.0 INTERSECT SELECT 12")]
    [InlineData("SELECT 12 EXCEPT SELECT 13.0")]
    [InlineData("SELECT a, typeof(a) FROM (SELECT a FROM u1 UNION SELECT 2.0)")]
    [InlineData("SELECT a, typeof(a) FROM (SELECT 1 AS a UNION SELECT a FROM u1)")]
    [InlineData("SELECT a, typeof(a) FROM (SELECT a FROM u1 INTERSECT SELECT 1.0)")]
    [InlineData("SELECT a, typeof(a) FROM (SELECT a FROM u1 EXCEPT SELECT 2)")]
    [InlineData("SELECT x, typeof(x) FROM (SELECT 12 AS x UNION SELECT 12.0)")]
    public void CompoundsKeepSqlitesRepresentativeWithoutOrderBy(string sql)
    {
        _pair.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT 12 UNION SELECT 12.0 ORDER BY 1")]
    [InlineData("SELECT a FROM u1 UNION SELECT 2.0 ORDER BY 1")]
    [InlineData("SELECT 1 UNION SELECT a FROM u1 ORDER BY 1")]
    [InlineData("SELECT a FROM u1 INTERSECT SELECT 1.0 ORDER BY 1")]
    [InlineData("SELECT a FROM u1 EXCEPT SELECT 2 ORDER BY 1")]
    [InlineData("SELECT x, typeof(x) FROM (SELECT 12 AS x UNION SELECT 12.0 UNION ALL SELECT 13) ORDER BY 1")]
    public void CompoundsKeepSqlitesRepresentativeWithOrderBy(string sql)
    {
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT a, typeof(a) FROM u1 UNION SELECT 1", "UNION")]
    [InlineData("SELECT a FROM u1 UNION ALL SELECT 1, 2", "UNION ALL")]
    [InlineData("SELECT a, 1 FROM u1 INTERSECT SELECT a FROM u1", "INTERSECT")]
    [InlineData("SELECT * FROM g EXCEPT SELECT 2", "EXCEPT")]
    public void CompoundsWithDifferentColumnCounts_Fail(string sql, string op)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth("CREATE TABLE u1(a)", "CREATE TABLE g(k, v)");
        harness.AssertSameError(sql, $"SELECTs to the left and right of {op} do not have the same number of result columns");
    }

    [Theory]
    [InlineData("SELECT group_concat(v) FROM (SELECT v FROM g ORDER BY v)")]
    [InlineData("SELECT group_concat(v, '-') FROM (SELECT v FROM g ORDER BY v DESC)")]
    [InlineData("SELECT group_concat(v, '-') FROM (SELECT v FROM g ORDER BY v DESC LIMIT 3)")]
    [InlineData("SELECT json_group_array(v) FROM (SELECT v FROM g ORDER BY v)")]
    [InlineData("SELECT count(*), group_concat(v) FROM (SELECT v FROM g WHERE k = 1 ORDER BY v)")]
    [InlineData("SELECT k, group_concat(v) FROM (SELECT k, v FROM g ORDER BY v) GROUP BY k ORDER BY k")]
    public void AggregatesOverOrderedSubqueries_KeepTheOrder(string sql)
    {
        _pair.AssertSameRows(sql);
        _pair.Exec("CREATE INDEX g_k ON g(k)");
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT c.rowid, p.rowid FROM c JOIN p ON p.id = c.pid ORDER BY 1")]
    [InlineData("SELECT p.rowid, c.oid, p._rowid_ FROM c, p WHERE p.id = c.pid ORDER BY 1")]
    [InlineData("SELECT n.rowid, oid, _rowid_ FROM n ORDER BY 1")]
    [InlineData("SELECT n.rowid, c.rowid FROM n JOIN c ON c.cid = n.b ORDER BY 1")]
    [InlineData("SELECT x.rowid, y.rowid FROM n x, n y WHERE x.b = 1 ORDER BY 2")]
    [InlineData("SELECT max(rowid), min(n.rowid) FROM n")]
    [InlineData("SELECT a FROM n WHERE n.rowid = 2")]
    [InlineData("SELECT a FROM n WHERE n.oid > 1")]
    [InlineData("SELECT (SELECT rowid FROM p WHERE p.id = 10) FROM n")]
    [InlineData("SELECT (SELECT p.rowid FROM p WHERE p.id = n.b * 10) FROM n ORDER BY 1")]
    [InlineData("SELECT rowid, (SELECT p.name FROM p WHERE p.id = c.pid) FROM c ORDER BY 1")]
    [InlineData("SELECT cid, label, (SELECT p.name FROM p WHERE p.id = c.pid) FROM c")]
    [InlineData("SELECT cid, (SELECT p.rowid FROM p WHERE p.id = c.pid) FROM c ORDER BY 1")]
    public void RowidReferencesReadTheirOwnTable(string sql)
    {
        _pair.AssertSameRows(sql);
    }

    [Fact]
    public void Reindex_DoesNotCountClearedEntriesAsChanges()
    {
        var db = _pair.Satsavi;
        DbHelper.Exec(db, "CREATE INDEX n_a ON n(a)");
        DbHelper.Exec(db, "CREATE INDEX n_b ON n(b)");
        string? before = DbHelper.Scalar(db, "SELECT total_changes()");
        using (var command = db.CreateCommand())
        {
            command.CommandText = "REINDEX";
            Assert.Equal(0, command.ExecuteNonQuery());
        }
        using (var command = db.CreateCommand())
        {
            command.CommandText = "REINDEX n_a";
            Assert.Equal(0, command.ExecuteNonQuery());
        }
        Assert.Equal(before, DbHelper.Scalar(db, "SELECT total_changes()"));
        Assert.Equal("ok", DbHelper.Scalar(db, "PRAGMA integrity_check"));
    }
}
