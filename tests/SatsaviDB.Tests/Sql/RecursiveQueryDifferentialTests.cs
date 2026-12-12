using Xunit;

namespace SatsaviDB.Tests;

public sealed class RecursiveQueryDifferentialTests
{
    private const string Endless = "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c) ";
    private const string Walk = "WITH RECURSIVE g(n, d) AS (SELECT 1, 0 UNION ALL SELECT e.c, g.d + e.w FROM e JOIN g ON e.p = g.n ";

    private static readonly string[] Tables =
    [
        "CREATE TABLE t(a, b)",
        "INSERT INTO t VALUES (1, 1), (1, 2), (2, 3), (3, 4), (3, 5), (4, 6)",
        "CREATE TABLE e(p, c, w)",
        "INSERT INTO e VALUES (1, 2, 9), (1, 3, 1), (2, 4, 5), (3, 5, 2), (3, 6, 7), (6, 7, 0)",
    ];

    private static void Same(params string[] queries)
        => SqliteScriptDifferential.AssertSameTranscript([.. Tables, .. queries]);

    [Fact]
    public void EndlessRecursion_StopsWhenTheReaderHasEnoughRows()
        => Same(
            Endless + "SELECT n * 2 FROM c WHERE n > 1 LIMIT 3",
            Endless + "SELECT n * 2 FROM c WHERE n > 1 LIMIT 3 OFFSET 2",
            Endless + "SELECT DISTINCT n / 3 FROM c LIMIT 3",
            Endless + "SELECT * FROM (SELECT n * 2 AS m FROM c) LIMIT 3",
            Endless + ", d AS (SELECT n * 2 AS m FROM c WHERE n % 2) SELECT m FROM d LIMIT 3",
            Endless + "SELECT EXISTS(SELECT 1 FROM c WHERE n > 5)",
            Endless + "SELECT (SELECT n FROM c WHERE n > 5)",
            Endless + "SELECT c.n, t.a FROM c CROSS JOIN t LIMIT 3",
            Endless + "SELECT count(*) FROM (SELECT n FROM c WHERE n % 2 LIMIT 5)",
            Endless + "SELECT n FROM c WHERE n > 2 UNION ALL SELECT 7 LIMIT 3",
            Endless + "SELECT n, (SELECT max(b) FROM t WHERE b <= n) FROM c LIMIT 3");

    [Fact]
    public void EndlessRecursion_StopsInsideWritesAndViews()
        => Same(
            Endless + "INSERT INTO t SELECT n * 10, n FROM c WHERE n > 2 LIMIT 2",
            Endless + "UPDATE t SET b = (SELECT n FROM c WHERE n > t.a LIMIT 1)",
            "SELECT a, b FROM t ORDER BY a, b",
            "CREATE VIEW v AS " + Endless + "SELECT n FROM c",
            "SELECT n FROM v WHERE n > 3 LIMIT 2",
            "SELECT n FROM v LIMIT 2");

    [Fact]
    public void LimitAndOffsetOfTheRecursion_AreApplied()
        => Same(
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 5 OFFSET 2) SELECT * FROM c",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 2 + 3) SELECT * FROM c",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 5 OFFSET 2) SELECT sum(n) FROM c",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION SELECT n + 1 FROM c WHERE n < 9 LIMIT -1 OFFSET 2) SELECT * FROM c",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 0) SELECT count(*) FROM c",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c LIMIT 6) SELECT n FROM c WHERE n % 2 LIMIT 2 OFFSET 1");

    [Fact]
    public void OrderOfTheRecursion_DecidesWhichRowComesNext()
        => Same(
            Walk + "ORDER BY 2) SELECT * FROM g",
            Walk + "ORDER BY 2 DESC) SELECT * FROM g",
            Walk + "ORDER BY 1 DESC LIMIT 4) SELECT * FROM g",
            Walk + "ORDER BY 2 DESC, 1 DESC) SELECT group_concat(n) FROM g",
            "WITH RECURSIVE c(n) AS (SELECT a FROM t UNION SELECT n + 1 FROM c WHERE n < 6 ORDER BY 1 DESC) SELECT n FROM c",
            "WITH RECURSIVE c(n) AS (SELECT a AS k FROM t UNION ALL SELECT n + 1 FROM c WHERE n < 4 ORDER BY k DESC) SELECT n FROM c",
            "WITH RECURSIVE c(n) AS (SELECT a FROM t UNION ALL SELECT n + 1 FROM c WHERE n < 4 ORDER BY n) SELECT n FROM c",
            "WITH RECURSIVE c(s) AS (VALUES ('b'), ('A'), ('c') UNION ALL SELECT s || 'x' FROM c WHERE length(s) < 3 ORDER BY 1 COLLATE NOCASE) SELECT * FROM c",
            "WITH RECURSIVE c(s) AS (VALUES ('b'), (NULL), ('c') UNION ALL SELECT s || 'x' FROM c WHERE length(s) < 3 ORDER BY 1 DESC NULLS FIRST) SELECT s FROM c");

    [Fact]
    public void SeveralRecursiveParts_AllReadEveryRow()
        => Same(
            "WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < 5 UNION ALL SELECT n + 10 FROM g WHERE n < 3) SELECT * FROM g",
            "WITH RECURSIVE g(n) AS (SELECT 1 UNION SELECT n + 1 FROM g WHERE n < 5 UNION SELECT n * 2 FROM g WHERE n < 9) SELECT count(*), sum(n) FROM g",
            "WITH RECURSIVE g(n, d) AS (SELECT 1, 0 UNION ALL SELECT e.c, (SELECT count(*) FROM t WHERE b <= g.d) FROM g JOIN e ON e.p = g.n UNION ALL SELECT e.c, g.d + 1 FROM g JOIN e ON e.p = g.n) SELECT * FROM g",
            "WITH RECURSIVE g(n) AS (SELECT n FROM g UNION ALL SELECT n + 1 FROM g) SELECT * FROM g");

    [Fact]
    public void RecursiveTables_CanBeReadSeveralTimes()
        => Same(
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 4) SELECT x.n, y.n FROM c x JOIN c y ON y.n = x.n + 1",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 4) SELECT x.n, y.n FROM (SELECT n FROM c) x JOIN (SELECT n FROM c) y ORDER BY 1, 2",
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 4), d(m) AS (SELECT n FROM c UNION ALL SELECT m * 10 FROM d WHERE m < 50) SELECT * FROM d",
            "WITH x AS (SELECT * FROM missing) SELECT 1");

    [Fact]
    public void OffsetOfDistinctRows_SkipsRowsAndNotDuplicates()
        => Same(
            "SELECT DISTINCT a FROM (SELECT a FROM t) LIMIT 2 OFFSET 1",
            "SELECT DISTINCT a FROM (SELECT a FROM t) WHERE a > 1 LIMIT -1 OFFSET 1",
            "SELECT DISTINCT column1 FROM (VALUES (1), (1), (2), (3)) LIMIT 2 OFFSET 1",
            "SELECT DISTINCT value FROM json_each('[1,1,2,3]') LIMIT 2 OFFSET 1",
            "SELECT DISTINCT a FROM t LIMIT 2 OFFSET 1",
            "SELECT DISTINCT a FROM t WHERE rowid > 1 LIMIT 2 OFFSET 1");

    [Fact]
    public void ResultNames_AreVisibleInJoinConditionsAndSubqueries()
        => Same(
            "SELECT w + 1 AS z, count(*) FROM t JOIN e ON z = 2 GROUP BY z",
            "SELECT w + 1 AS z FROM t LEFT JOIN e ON e.c = t.b AND z = 2 ORDER BY t.rowid",
            "SELECT a FROM t JOIN e ON count(*) = 2",
            "SELECT a AS z FROM t WHERE EXISTS (SELECT 1 FROM e WHERE w = z) ORDER BY b",
            "SELECT a AS z FROM t ORDER BY (SELECT max(w) FROM e WHERE w > z), b",
            "SELECT a AS z, (SELECT max(w) FROM e WHERE w > z) FROM t",
            "SELECT a + 1 AS z FROM t GROUP BY a HAVING EXISTS (SELECT 1 FROM e WHERE c = z)");

    [Fact]
    public void InTable_ReadsItsOnlyColumn()
        => Same(
            "CREATE TABLE q(k)",
            "INSERT INTO q VALUES (2), (3)",
            "SELECT a, b FROM t WHERE a IN q ORDER BY b",
            "SELECT a, b FROM t WHERE a NOT IN main.q ORDER BY b",
            "WITH x AS (SELECT 1) SELECT a, b FROM t WHERE a IN x ORDER BY b",
            "SELECT a FROM t WHERE (a, b) IN t ORDER BY b",
            "SELECT a FROM t WHERE a IN t",
            "SELECT a FROM t WHERE a IN missing",
            "SELECT a FROM t WHERE a IN (SELECT a, b FROM t)",
            "SELECT (SELECT a, b FROM t)");
}
