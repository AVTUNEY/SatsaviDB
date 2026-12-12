using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PlannerSubqueryDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public PlannerSubqueryDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE t1(id INTEGER PRIMARY KEY, a TEXT)",
            "INSERT INTO t1 VALUES (1, 'x'), (2, 'y'), (3, 'z'), (4, NULL)",
            "CREATE TABLE t2(id INTEGER PRIMARY KEY, t1id INTEGER, b TEXT)",
            "INSERT INTO t2 VALUES (10, 1, 'p'), (11, 2, 'q'), (12, 9, 'r'), (13, NULL, 's')",
            "CREATE TABLE t3(id INTEGER PRIMARY KEY, t1id INTEGER, c TEXT)",
            "INSERT INTO t3 VALUES (20, 1, 'm'), (21, 1, 'n'), (22, 3, 'o'), (23, NULL, 'w')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t2 JOIN t3 ON t2.t1id = t3.t1id WHERE t2.t1id = t1.id)")]
    [InlineData("SELECT id FROM t1 WHERE NOT EXISTS (SELECT 1 FROM t2 JOIN t3 ON t2.t1id = t3.t1id WHERE t2.t1id = t1.id)")]
    [InlineData("SELECT id, (SELECT count(*) FROM t2 JOIN t3 ON t2.t1id = t3.t1id WHERE t2.t1id = t1.id) FROM t1")]
    [InlineData("SELECT id, (SELECT max(c) FROM t3 WHERE t3.t1id = t1.id AND c > 'a') FROM t1")]
    [InlineData("SELECT id FROM t1 WHERE id IN (SELECT t1id FROM t3 WHERE t3.c > t1.a)")]
    [InlineData("SELECT id FROM t1 WHERE id IN (SELECT t1id FROM t3 WHERE t3.c < t1.a)")]
    [InlineData("SELECT id FROM t1 WHERE id NOT IN (SELECT t1id FROM t3 WHERE t3.c < t1.a AND t3.t1id IS NOT NULL)")]
    [InlineData("SELECT id, (SELECT c FROM t3 WHERE t3.t1id = t1.id ORDER BY c DESC LIMIT 1) FROM t1")]
    [InlineData("SELECT x.id, (SELECT count(*) FROM t3 WHERE t3.t1id = x.id AND EXISTS (SELECT 1 FROM t2 WHERE t2.t1id = x.id)) FROM t1 x")]
    [InlineData("SELECT id, (SELECT sum(t3.id) FROM t3 WHERE t3.t1id = t1.id UNION ALL SELECT 0 LIMIT 1) FROM t1")]
    [InlineData("SELECT id, (SELECT name FROM (SELECT t1.a AS name)) FROM t1")]
    [InlineData("SELECT id, (SELECT group_concat(b) FROM t2 WHERE t2.t1id <= t1.id AND t2.b > coalesce(t1.a, '')) FROM t1")]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t1 WHERE t1.id > 2)")]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t1 WHERE t1.id > 5)")]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t2 t1 WHERE t1.id > 11)")]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t2 WHERE id > 11)")]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t2 WHERE id = t1.id + 9)")]
    [InlineData("SELECT id, (SELECT count(*) FROM t2 WHERE id > 10) FROM t1")]
    [InlineData("WITH w AS (SELECT 1 AS v UNION ALL SELECT 3) SELECT id FROM t1 WHERE id IN (SELECT v FROM w)")]
    [InlineData("WITH w AS (SELECT 1 AS v UNION ALL SELECT 3) SELECT id, (SELECT count(*) FROM w WHERE v <= t1.id) FROM t1")]
    [InlineData("WITH w AS (SELECT 1 AS v) SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM w WHERE v = t1.id)")]
    [InlineData("WITH w AS (SELECT 2 AS v) SELECT id, (WITH w AS (SELECT 3 AS v) SELECT v FROM w) FROM t1")]
    public void CorrelatedAndScopedSubqueries_MatchSqlite(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX t2_t1id ON t2(t1id)", "CREATE INDEX t3_t1id ON t3(t1id)");
        _db.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT id FROM t1 WHERE id IN (SELECT t1id FROM t3 WHERE c > ?1) ORDER BY id", "m")]
    [InlineData("SELECT id, (SELECT count(*) FROM t3 WHERE t3.t1id = t1.id AND c <> ?1) FROM t1 ORDER BY id", "n")]
    [InlineData("SELECT id FROM t1 WHERE EXISTS (SELECT 1 FROM t2 JOIN t3 ON t2.t1id = t3.t1id WHERE t2.t1id = t1.id AND t3.c = ?1) ORDER BY id", "n")]
    public void ParametersInsideSubqueries_MatchSqlite(string sql, string parameter)
    {
        _db.AssertSameRows(sql, parameter);
    }

    [Fact]
    public void TableAggregatesOverAddedColumns_UseColumnDefaults()
    {
        _db.Exec(
            "CREATE TABLE e(id INTEGER PRIMARY KEY, a INTEGER)",
            "INSERT INTO e VALUES (1, 1), (2, 2), (3, 3)",
            "ALTER TABLE e ADD COLUMN b INTEGER DEFAULT 5",
            "ALTER TABLE e ADD COLUMN s TEXT DEFAULT 'zz'",
            "INSERT INTO e VALUES (4, 4, 7, 'aa'), (5, 5, NULL, NULL)");

        string[] fastPathQueries =
        {
            "SELECT count(b), sum(b), total(b), min(b), max(b), avg(b) FROM e",
            "SELECT count(b) FROM e",
            "SELECT sum(b) FROM e",
            "SELECT max(s), min(s), count(s) FROM e",
            "SELECT count(*) FROM e WHERE b = 5",
        };
        string[] generalPathQueries =
        {
            "SELECT count(b + 0), sum(b + 0), total(b + 0), min(b + 0), max(b + 0), avg(b + 0) FROM e",
            "SELECT count(b + 0) FROM e",
            "SELECT sum(b + 0) FROM e",
            "SELECT max(s || ''), min(s || ''), count(s || '') FROM e",
            "SELECT count(*) FROM e WHERE b + 0 = 5",
        };

        for (int i = 0; i < fastPathQueries.Length; i++)
        {
            _db.AssertSameRows(fastPathQueries[i]);
            _db.AssertSameRows(generalPathQueries[i]);
            Assert.Equal(_db.QuerySatsavi(generalPathQueries[i]), _db.QuerySatsavi(fastPathQueries[i]));
        }
    }
}
