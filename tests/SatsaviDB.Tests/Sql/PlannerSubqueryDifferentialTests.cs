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
