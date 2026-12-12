using Xunit;

namespace SatsaviDB.Tests;

public sealed class SpilledSortDifferentialTests
{
    private const string Fill =
        "WITH RECURSIVE s(v) AS (SELECT 1 UNION ALL SELECT v + 1 FROM s WHERE v < 60000) " +
        "INSERT INTO t SELECT v, 'k' || (v * 7919 % 13), CASE v % 5 WHEN 0 THEN NULL WHEN 1 THEN v % 17 ELSE 'n' || (v % 41) END, v % 101 FROM s";

    private static void Same(params string[] queries)
        => SqliteScriptDifferential.AssertSameTranscript(["CREATE TABLE t(id INTEGER PRIMARY KEY, k TEXT COLLATE NOCASE, n, v INTEGER)", Fill, .. queries]);

    [Fact]
    public void GroupsOfALargeSort_AreNotSplit()
        => Same(
            "SELECT k, count(*), min(v), max(id) FROM t GROUP BY k ORDER BY k",
            "SELECT x.k, count(*), max(y.v) FROM t x, (SELECT v FROM t WHERE id < 9) y GROUP BY x.k ORDER BY x.k",
            "SELECT x.k, x.n, count(*), sum(y.v) FROM t x, (SELECT v FROM t WHERE id < 4) y WHERE x.id < 30000 GROUP BY x.k, x.n HAVING min(x.id) < 500 ORDER BY 1, 2",
            "SELECT k, group_concat(DISTINCT v % 3), count(DISTINCT n) FROM t GROUP BY k ORDER BY k",
            "SELECT n, min(k), max(k) FROM t GROUP BY n ORDER BY n");

    [Fact]
    public void RowsOfALargeSort_KeepTheirValues()
        => Same(
            "SELECT k, n, id FROM t ORDER BY n, k, id LIMIT 40 OFFSET 41000",
            "SELECT count(*), count(DISTINCT w) FROM (SELECT k || lag(k, 1, '') OVER (ORDER BY n, k, id) AS w FROM t)",
            "SELECT sum(r), max(p), min(f) FROM (SELECT rank() OVER (PARTITION BY k ORDER BY n, id) AS r, lag(n) OVER (PARTITION BY k ORDER BY id) AS p, first_value(n) OVER (PARTITION BY k ORDER BY v, id) AS f FROM t)",
            "SELECT count(*) FROM (SELECT DISTINCT k, n FROM t ORDER BY n, k)",
            "SELECT count(*) FROM (SELECT k, n, v FROM t UNION SELECT k, n, v FROM t)");
}
