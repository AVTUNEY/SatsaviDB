using System;
using System.Threading.Tasks;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RandomQueryRegressionTests
{
    private static SqliteDifferentialPair CreateTables()
    {
        var db = new SqliteDifferentialPair();
        db.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, c REAL, s TEXT, n TEXT COLLATE NOCASE, v)",
            "INSERT INTO t VALUES (1, 2, 1, 0.5, 'a', 'x', 1), (2, 3, 3, 1.5, 'b', 'X', '3'), (3, 2, 3, NULL, '1', 'y', 0), (4, NULL, 1, 2.0, NULL, NULL, NULL), (5, -1, 4, 3, 'ab', 'Y', 'z')",
            "CREATE TABLE u(k INTEGER, w INTEGER, s TEXT)", "INSERT INTO u VALUES (1, 100, 'a'), (3, 300, '1'), (9, 900, NULL), (NULL, 0, 'b')",
            "CREATE TABLE d(id INTEGER PRIMARY KEY, label TEXT)", "INSERT INTO d VALUES (1, 'one'), (3, 'three')", "CREATE INDEX ta ON t(a)");
        return db;
    }

    [Theory]
    [InlineData("SELECT id FROM t WHERE v = '3' OR a")]
    [InlineData("SELECT -1 FROM t WHERE (v = '3' OR s BETWEEN 5 AND 0)")]
    [InlineData("SELECT id FROM t WHERE v < 3 AND (id <> a OR v)")]
    [InlineData("SELECT id FROM t WHERE (a IS NULL OR (b OR b <= -1)) AND NOT (s = 'b')")]
    [InlineData("SELECT id, b * b - a FROM t WHERE id < (SELECT sum(c) FROM t z WHERE t.v = 'z') OR (v >= 0 AND b > a)")]
    [InlineData("SELECT id, b FROM t WHERE (a = 2 OR b = 3) AND b < 4")]
    [InlineData("SELECT id FROM t WHERE a = '-1'")]
    [InlineData("SELECT id FROM t WHERE a <> '-1' OR b > '-2'")]
    public void ConditionsWithOr(string query) => AssertSameRowsInTime(query);

    [Theory]
    [InlineData("SELECT t.id, d.label FROM t LEFT JOIN d ON d.id = t.a WHERE t.id < 4 ORDER BY t.id LIMIT 0")]
    [InlineData("SELECT t.id, d.label FROM t LEFT JOIN d ON d.id = t.a WHERE t.id < 4 ORDER BY t.id LIMIT 50")]
    [InlineData("SELECT DISTINCT t.id, 5 FROM t, u ORDER BY 1 DESC LIMIT 2 OFFSET 1")]
    [InlineData("SELECT DISTINCT a FROM t ORDER BY a LIMIT 2 OFFSET 1")]
    public void LimitsAndOffsets(string query) => AssertSameRowsInTime(query);

    [Theory]
    [InlineData("SELECT t.id, u.w FROM t FULL JOIN u ON u.k = t.a WHERE t.id > 2")]
    [InlineData("SELECT count(t.id), count(*) FROM t FULL JOIN u ON u.k = t.a + 1 WHERE t.id IS NOT NULL")]
    [InlineData("SELECT t.id, u.w FROM t FULL JOIN u ON u.k = t.a ORDER BY 2, 1 LIMIT 3 OFFSET 1")]
    [InlineData("SELECT DISTINCT t.a FROM t FULL JOIN u ON u.k = t.a")]
    [InlineData("SELECT t.a, count(u.k) FROM t FULL JOIN u ON u.k = t.a GROUP BY t.a HAVING count(*) > 0")]
    [InlineData("SELECT * FROM t FULL JOIN u ON u.k = t.a JOIN d ON d.id = u.k")]
    [InlineData("SELECT t.id, y.id, u.k FROM t JOIN t y ON y.id = t.id FULL JOIN u ON u.k = t.a")]
    [InlineData("SELECT t.id, u.k, d.id FROM t RIGHT JOIN u ON u.k = t.a FULL JOIN d ON d.id = u.k")]
    [InlineData("SELECT * FROM (SELECT id AS i, a FROM t) x JOIN d ON d.id = x.i RIGHT JOIN (SELECT k, w FROM u) y ON y.k = x.i")]
    [InlineData("SELECT t.id, u.k FROM t FULL JOIN u ON u.k = t.a WHERE EXISTS (SELECT 1 FROM t q WHERE q.id = u.k OR q.a = t.a)")]
    [InlineData("SELECT t.id, (SELECT max(id) FROM d WHERE d.id <= u.k) FROM t FULL JOIN u ON u.k = t.a WHERE u.w IN (SELECT w FROM u WHERE w > 100)")]
    [InlineData("WITH z AS (SELECT a, count(*) AS c FROM t GROUP BY a) SELECT x.c FROM u FULL JOIN z x ON x.a = u.k WHERE x.a < 3")]
    public void FullAndRightJoins(string query) => AssertSameRowsInTime(query);

    [Theory]
    [InlineData("WITH z AS (SELECT a FROM t) SELECT x.a, y.a FROM z x, z y")]
    [InlineData("WITH z AS (SELECT a, id FROM t) SELECT x.id, y.id FROM z x LEFT JOIN z y ON x.a = y.a")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT x.n, y.n FROM r x JOIN r y ON y.n > x.n")]
    [InlineData("WITH z AS (SELECT a FROM t) SELECT a FROM z UNION SELECT a + 1 FROM z")]
    [InlineData("WITH z AS (SELECT a FROM t) SELECT x.a FROM z x JOIN z y ON x.a = y.a EXCEPT SELECT a FROM z WHERE a > 2")]
    [InlineData("WITH t AS (SELECT * FROM t) SELECT 1")]
    [InlineData("WITH x AS (SELECT missing FROM nowhere) SELECT 1")]
    public void CommonTablesReadMoreThanOnceOrNever(string query) => AssertSameRowsInTime(query);

    [Theory]
    [InlineData("SELECT a, a, count(*) FROM t GROUP BY a, a")]
    [InlineData("SELECT a, count(*), a FROM t GROUP BY a")]
    [InlineData("SELECT a, count(*) FROM t GROUP BY 1, 1")]
    [InlineData("SELECT a, count(*) FROM t GROUP BY a HAVING count(*) FILTER (WHERE b = 3) < 1")]
    [InlineData("SELECT 1 + count(*) FILTER (WHERE b = 3), max(n) FILTER (WHERE id < 4) || '!', abs(total(a) FILTER (WHERE a < 0)) FROM t")]
    [InlineData("SELECT a FROM t GROUP BY a HAVING min(n) FILTER (WHERE id > 1) = 'x'")]
    [InlineData("SELECT x.p, max(x.p), count(*) FROM (SELECT 4 AS p FROM t) x JOIN u ON u.k < x.p GROUP BY x.p")]
    [InlineData("SELECT x.p, count(*) FROM (SELECT 2 AS p, a FROM t) x GROUP BY x.p")]
    [InlineData("SELECT x.a, x.p FROM (SELECT 1 AS p, a FROM t) x ORDER BY x.p, x.a")]
    [InlineData("SELECT id FROM t WHERE v IN (SELECT y.id FROM d y WHERE y.id IS NOT NULL AND y.id LIKE '%1')")]
    [InlineData("SELECT x.a FROM t x JOIN t y ON y.a = x.id LEFT JOIN t z ON z.v = x.c WHERE NOT EXISTS (SELECT 1 FROM t q WHERE q.b = y.id) GROUP BY x.a, z.b")]
    [InlineData("SELECT count(*) FROM u JOIN t ON t.id = u.k WHERE (SELECT count(*) FROM d WHERE d.id = t.b) > 0")]
    [InlineData("SELECT id FROM t WHERE id NOT IN (SELECT t.r FROM (SELECT k AS r FROM u WHERE k IS NOT NULL) t WHERE t.a = 2)")]
    [InlineData("SELECT x.id, y.id, d.id FROM t x CROSS JOIN t y ON y.a = x.a CROSS JOIN d ON d.id > y.c")]
    [InlineData("SELECT c FROM t UNION SELECT id FROM t")]
    [InlineData("SELECT a FROM t UNION SELECT id - 1 FROM t WHERE id < 3")]
    [InlineData("SELECT count(*) FILTER (WHERE y.id <> z.b) FROM t x JOIN t y ON y.id = x.id JOIN t z ON z.n = y.n")]
    [InlineData("SELECT u.s, count(u.k) FROM d JOIN t ON t.a = d.id JOIN u ON u.k = t.b GROUP BY u.s")]
    [InlineData("SELECT count(*), sum(u.w) FROM d JOIN t ON t.id = d.id JOIN u ON u.k = t.b")]
    [InlineData("SELECT x.a FROM (SELECT y.a AS a FROM t y WHERE y.b >= 1) x WHERE EXISTS (SELECT 1 FROM u WHERE u.k = x.a)")]
    public void GroupingFiltersAndRewrites(string query) => AssertSameRowsInTime(query);

    [Fact]
    public void OrdinalsOutsideTheResult_AreErrors()
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth("CREATE TABLE t(a)");
        harness.AssertSameError("SELECT 5 FROM t GROUP BY 5", "1st GROUP BY term out of range - should be between 1 and 1");
        harness.AssertSameError("SELECT a, a FROM t GROUP BY a, 3", "2nd GROUP BY term out of range - should be between 1 and 2");
    }

    private static void AssertSameRowsInTime(string query)
    {
        var comparison = Task.Run(() =>
        {
            using SqliteDifferentialPair db = CreateTables();
            db.AssertSameRowsUnordered(query);
        });
        Assert.True(((IAsyncResult)comparison).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(20)), $"the query does not finish: {query}");
        comparison.GetAwaiter().GetResult();
    }
}
