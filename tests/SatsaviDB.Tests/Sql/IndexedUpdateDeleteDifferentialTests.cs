using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class IndexedUpdateDeleteDifferentialTests
{
    private static readonly string[] s_indexSets =
    [
        "", "CREATE INDEX x1 ON t(a, b)", "CREATE INDEX x1 ON t(a, b, c)", "CREATE INDEX x1 ON t(b, a)", "CREATE INDEX x1 ON t(a)",
        "CREATE UNIQUE INDEX x1 ON t(a, b, id)", "CREATE INDEX x1 ON t(a, b) WHERE c > 1", "CREATE INDEX x1 ON t(a, b + c)",
        "CREATE INDEX x1 ON t(s, b)", "CREATE INDEX x1 ON t(s COLLATE NOCASE, b)", "CREATE INDEX x1 ON t(a DESC, b)",
        "CREATE INDEX x1 ON t(b, a DESC)", "CREATE INDEX x1 ON t(a DESC, b DESC, c)",
    ];

    public static IEnumerable<object[]> Filters()
    {
        foreach (string filter in new[]
                 {
                     "a = 2 AND b = 20", "b = 20 AND a = 2", "a = 2 AND b = 20 AND c = 3", "a = 2 AND b = 20 AND c > 2", "a = 2 AND b > 10",
                     "a = 2 AND b BETWEEN 10 AND 20", "a = 2 AND b IN (10, 30)", "a IN (2, 3) AND b = 10", "a = 2 AND c = 3", "a = 2 AND b IS NULL",
                     "a IS NULL AND b = 10", "a > 1 AND b = 10", "a = 2 AND b = 20 AND v", "a = 2 AND NOT v", "a = 2 AND b = 20 OR id = 1",
                     "s = 'x' AND b = 10", "s = 'X' AND b = 10", "s LIKE 'x%' AND b = 10", "a = 2 AND b = 20.0", "a = '2' AND b = '20'",
                     "a = 2 AND b + c = 23", "a = 2 AND b = (SELECT 20)", "a = 2 AND EXISTS (SELECT 1 FROM t z WHERE z.a = t.a AND z.b = 30)",
                     "a = 2 AND id BETWEEN 2 AND 3", "a = 2 AND b < c", "a = 2 AND b <> 20", "a = NULL", "a = 2 AND b = NULL", "a = 9 AND b = 9",
                     "a < 3", "a <= 2 AND a > 1", "a >= 2 AND a < 3", "a > 1 AND a < 3 AND b = 20", "b = 10 AND a >= 2 AND a <= 3", "b = 10 AND a < 3", "a > NULL",
                     "a = 2 AND b > 10 AND b <= 30", "a = 2 AND b < 30 AND c = 3", "b IN (SELECT b FROM t WHERE a = 3)", "a = (SELECT max(a) FROM t)",
                 })
            yield return [filter];
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public void Select_ReturnsExactlyTheMatchingRows(string filter)
    {
        foreach (string index in s_indexSets)
        {
            using SqliteDifferentialPair db = CreateTable(index);
            foreach (string select in new[]
                     {
                         "SELECT id FROM t WHERE {0} ORDER BY id", "SELECT count(*) FROM t WHERE {0}", "SELECT count(b), sum(b), min(b), max(b) FROM t WHERE {0}",
                         "SELECT min(a), max(a) FROM t WHERE {0}", "SELECT a, count(*), sum(c) FROM t WHERE {0} GROUP BY a ORDER BY a",
                         "SELECT b, count(*) FROM t WHERE {0} GROUP BY b ORDER BY b", "SELECT a, b, id FROM t WHERE {0} ORDER BY a, b, id",
                         "SELECT a, b, id FROM t WHERE {0} ORDER BY a DESC, b DESC, id DESC LIMIT 2", "SELECT DISTINCT a FROM t WHERE {0} ORDER BY a",
                         "SELECT count(DISTINCT b) FROM t WHERE {0}", "SELECT id, w FROM (SELECT id, a, b, c, s, v FROM t) t, u WHERE u.k = t.c AND {0} ORDER BY id, w",
                         "SELECT t.id, u.w FROM t JOIN u ON u.k = t.c WHERE {0} ORDER BY t.id, u.w", "SELECT t.id, u.w FROM t LEFT JOIN u ON u.k = t.c WHERE {0} ORDER BY t.id, u.w",
                         "SELECT t.id, u.w FROM u JOIN t ON u.k = t.c WHERE {0} ORDER BY t.id, u.w", "SELECT u.w, count(*), sum(t.b) FROM t JOIN u ON u.k = t.c WHERE {0} GROUP BY u.w ORDER BY u.w",
                         "SELECT count(*), sum(u.w) FROM t JOIN u ON u.k = t.c WHERE {0}", "SELECT t.a, count(u.w) FROM t LEFT JOIN u ON u.k = t.c WHERE {0} GROUP BY t.a ORDER BY t.a",
                         "SELECT id, row_number() OVER (PARTITION BY a ORDER BY id) FROM t WHERE {0} ORDER BY id",
                         "SELECT u.w, (SELECT count(*) FROM t WHERE {0} AND t.c = u.k) FROM u ORDER BY u.w", "SELECT id FROM t WHERE {0} ORDER BY b, id", "SELECT id FROM t WHERE {0} ORDER BY b DESC, id",
                         "SELECT EXISTS (SELECT 1 FROM t WHERE {0})",
                     })
                db.AssertSameRows(string.Format(System.Globalization.CultureInfo.InvariantCulture, select, filter));
        }
    }

    private static SqliteDifferentialPair CreateTable(string index)
    {
        var db = new SqliteDifferentialPair();
        db.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, c INTEGER, s TEXT, v)",
            "INSERT INTO t VALUES (1, 2, 10, 1, 'x', 1), (2, 2, 20, 3, 'X', 0), (3, 2, 30, 3, 'xy', 1), (4, 3, 10, 3, 'x', 0), " +
            "(5, NULL, 10, 4, NULL, 1), (6, 2, NULL, 5, 'x', NULL), (7, 2, 20, 2, 'y', 1), (8, 1, 20, 3, 'x', 0)",
            "CREATE TABLE u(k INTEGER, w INTEGER)", "INSERT INTO u VALUES (1, 100), (3, 300), (3, 301), (5, 500), (NULL, 0)", "CREATE INDEX uk ON u(k)");
        if (index.Length > 0)
            db.Exec(index);
        return db;
    }

    [Theory]
    [InlineData("v DESC, a")]
    [InlineData("a DESC, v DESC")]
    [InlineData("a, v DESC")]
    [InlineData("v DESC")]
    public void DescendingIndexes_FindTheSameRowsAfterAnalyzeAndGrouping(string columns)
    {
        using SqliteDifferentialPair db = CreateTable($"CREATE INDEX x1 ON t({columns})");
        db.Exec("INSERT INTO t VALUES (20, 2, 5, 1, 's', '2.0'), (21, 5, 5, 1, 's', 'b'), (22, 2, 5, 1, 's', 1.5), (23, 1, 5, 1, 's', 7)");
        string[] filters = ["v < 4", "v <= 1", "v > 0", "v >= '2'", "v < 'b'", "a = 2 AND v < 4", "a = 2 AND v >= 1", "a < 3", "a >= 2 AND v > 0", "v IS NULL", "v = 1.5"];
        foreach (string preparation in new[] { "SELECT v, count(*) FROM t GROUP BY v", "ANALYZE", "INSERT INTO t VALUES (30, 2, 6, 1, 's', 3), (31, 4, 6, 1, 's', NULL)" })
        {
            db.Exec(preparation);
            foreach (string filter in filters)
            {
                db.AssertSameRows($"SELECT id, b, v FROM t WHERE {filter} ORDER BY id");
                db.AssertSameRows($"SELECT min(b), max(v), count(*) FROM t WHERE {filter}");
                db.AssertSameRows($"SELECT v, id FROM t WHERE {filter} ORDER BY v DESC, id");
            }
        }
        db.AssertIntegrityOk();
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public void UpdateAndDelete_TouchExactlyTheMatchingRows(string filter)
    {
        foreach (string index in s_indexSets)
        {
            foreach (string statement in new[]
                     {
                         $"DELETE FROM t WHERE {filter}", $"UPDATE t SET c = c + 100 WHERE {filter}", $"UPDATE t SET b = b + 1 WHERE {filter}",
                         $"UPDATE t SET a = a + 1, v = 7 WHERE {filter}", $"UPDATE t SET id = id + 100 WHERE {filter}",
                         $"UPDATE OR REPLACE t SET b = 20 WHERE {filter}",
                     })
            {
                using SqliteDifferentialPair db = CreateTable(index);
                db.Exec(statement);
                db.AssertSameRows("SELECT changes()");
                db.AssertSameRows("SELECT * FROM t ORDER BY id");
                db.AssertIntegrityOk();
            }
        }
    }
}
