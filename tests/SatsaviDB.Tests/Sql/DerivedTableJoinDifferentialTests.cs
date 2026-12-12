using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class DerivedTableJoinDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public DerivedTableJoinDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE a(id INTEGER PRIMARY KEY, i, j, n)",
            "CREATE TABLE b(id INTEGER PRIMARY KEY, i, j, m)",
            "INSERT INTO a VALUES (1, 1, 10, 'a1'), (2, 2, 20, 'a2'), (3, 3, 30, 'a3'), (4, NULL, 40, 'a4')",
            "INSERT INTO b VALUES (1, 1, 1, 'b1'), (2, 2, 2, 'b2'), (3, 2, 30, 'b3'), (4, 9, 4, NULL), (5, NULL, 5, 'b5')",
            "CREATE VIEW bv AS SELECT i, j AS w FROM b WHERE j > 1",
            "CREATE VIEW bx(i, j) AS SELECT x.i, x.j * 2 FROM b x WHERE x.j < 10");
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> Sources()
    {
        string[] sources =
        [
            "(SELECT i FROM b WHERE j > 1)", "(SELECT i, j FROM b)", "(SELECT i, j, m FROM b WHERE m IS NOT NULL)",
            "(SELECT x.i, x.j FROM b x WHERE x.j > 1)", "(SELECT i, i + 1 AS k, 1 AS one FROM b WHERE i > 0)",
            "(SELECT b.i, rowid AS r FROM b WHERE b.id < 4)", "(SELECT j AS i, i AS j FROM b)", "(SELECT i FROM a WHERE n <> 'a1')",
            "(SELECT a.i, a.j FROM a WHERE a.j > 10)", "(SELECT i, coalesce(m, 'none') AS m FROM b)", "bv", "bx",
            "(SELECT DISTINCT i FROM b)", "(SELECT i, max(j) AS j FROM b GROUP BY i)", "(SELECT i FROM b ORDER BY j DESC LIMIT 2)",
            "(SELECT i FROM bv WHERE w > 2)", "(SELECT i FROM (SELECT i, j FROM b WHERE j > 1) WHERE j < 10)",
            "(SELECT i FROM b WHERE EXISTS (SELECT 1 FROM a WHERE a.i = b.i))", "(SELECT (SELECT max(j) FROM a WHERE a.i = b.i) AS i FROM b)",
        ];
        string[] shapes =
        [
            "SELECT s.i FROM a JOIN {0} s ON a.i = s.i",
            "SELECT a.n, s.i FROM a, {0} s WHERE a.i = s.i",
            "SELECT a.n, s.i FROM {0} s JOIN a ON a.i = s.i",
            "SELECT a.n, s.i FROM a LEFT JOIN {0} s ON a.i = s.i",
            "SELECT a.n, s.i FROM {0} s LEFT JOIN a ON a.i = s.i",
            "SELECT a.n FROM a LEFT JOIN {0} s ON a.i = s.i WHERE s.i IS NULL",
            "SELECT a.n, s.i FROM a LEFT JOIN {0} s ON a.i = s.i AND s.i > 1 WHERE a.j > 10",
            "SELECT a.n, s.i FROM a LEFT JOIN {0} s ON a.i = s.i WHERE s.i > 1",
            "SELECT a.n, s.i FROM a RIGHT JOIN {0} s ON a.i = s.i",
            "SELECT a.n, s.i FROM a FULL JOIN {0} s ON a.i = s.i",
            "SELECT p.i, q.i FROM {0} p JOIN {0} q ON p.i = q.i",
            "SELECT p.i, q.i FROM {0} p LEFT JOIN {0} q ON p.i = q.i + 1",
            "SELECT a.n, b.m, s.i FROM a JOIN b ON a.i = b.i JOIN {0} s ON s.i = b.i",
            "SELECT count(*), sum(s.i), sum(a.j) FROM a JOIN {0} s ON a.i = s.i",
            "SELECT s.i, count(*) FROM a JOIN {0} s ON a.i = s.i GROUP BY s.i",
            "SELECT s.i, a.n FROM a JOIN {0} s ON a.i = s.i ORDER BY s.i DESC, a.n",
            "SELECT a.n, (SELECT count(*) FROM {0} s WHERE s.i = a.i) FROM a",
            "SELECT n FROM a WHERE i IN (SELECT s.i FROM {0} s)",
            "SELECT n FROM a WHERE EXISTS (SELECT 1 FROM {0} s WHERE s.i = a.i AND s.i > 1)",
            "SELECT i FROM {0} WHERE i > 1",
            "SELECT a.n, s.* FROM a JOIN {0} s ON s.i = a.i",
        ];
        foreach (string source in sources)
        {
            foreach (string shape in shapes)
                yield return [string.Format(shape, source)];
        }
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void DerivedTablesInJoins_MatchSqlite(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX a_i ON a(i)", "CREATE INDEX b_i ON b(i)", "CREATE INDEX b_ij ON b(i, j)", "ANALYZE");
        _db.AssertSameRowsUnordered(sql);
    }

    [Fact]
    public void AggregatedSubqueryJoinedToDuplicateKeys_KeepsRowsAndTotals()
    {
        _db.Exec(
            "CREATE TABLE customers(id INTEGER, region TEXT)",
            "CREATE TABLE orders(id INTEGER PRIMARY KEY, customer_id INTEGER, total REAL)",
            "INSERT INTO customers VALUES (1, 'east'), (1, 'east'), (2, 'west')",
            "INSERT INTO orders VALUES (1, 1, 600.0), (2, 1, 700.0), (3, 2, 1500.0)");
        _db.AssertSameRowsUnordered(
            "SELECT c.id, c.region, s.order_total FROM customers c JOIN (SELECT customer_id, SUM(total) AS order_total " +
            "FROM orders GROUP BY customer_id) s ON c.id = s.customer_id WHERE s.order_total > 1000 LIMIT 500");
    }
}
