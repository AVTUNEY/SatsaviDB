using System.Collections.Generic;
using System.Globalization;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class DerivedTableShadowingDifferentialTests
{
    private static readonly string[] s_queries =
    [
        "SELECT id, w FROM {0}, u WHERE u.k = t.c AND t.a = 2 ORDER BY 1, 2", "SELECT id, w FROM {0} JOIN u ON u.k = t.c WHERE t.a > 1 ORDER BY 1, 2",
        "SELECT id, w FROM u JOIN {0} ON u.k = t.c AND t.a = 3 ORDER BY 1, 2", "SELECT w, id FROM u LEFT JOIN {0} ON u.k = t.c AND t.a = 2 ORDER BY 1, 2",
        "SELECT id FROM {0} WHERE t.a = 2 ORDER BY 1", "SELECT count(*) FROM {0} WHERE t.a = 2", "SELECT count(*) FROM {0}", "SELECT min(a), max(a) FROM {0}",
        "SELECT a, count(*) FROM {0} GROUP BY a ORDER BY a", "SELECT a FROM {0} ORDER BY a DESC LIMIT 1", "SELECT DISTINCT a FROM {0} ORDER BY a",
        "SELECT w FROM u WHERE EXISTS (SELECT 1 FROM {0} WHERE t.c = u.k AND t.a = 2) ORDER BY 1", "SELECT u.w, (SELECT max(id) FROM {0} WHERE t.c = u.k) FROM u ORDER BY 1",
        "SELECT w FROM u WHERE u.k IN (SELECT c FROM {0} WHERE t.a = 2) ORDER BY 1", "SELECT id, row_number() OVER (PARTITION BY a ORDER BY id) FROM {0} ORDER BY 1, 2",
        "SELECT t.id, z.id FROM {0} JOIN u q ON q.k = t.c JOIN main.t z ON z.a = t.a ORDER BY 1, 2", "SELECT w, count(*) FROM {0} JOIN u ON u.k = t.c WHERE t.a >= 2 GROUP BY w ORDER BY w",
    ];

    private static SqliteDifferentialPair CreateTables()
    {
        var db = new SqliteDifferentialPair();
        db.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a INTEGER, c INTEGER, s TEXT COLLATE NOCASE, r REAL, v)",
            "INSERT INTO t VALUES (1, 2, 1, 'x', 1.5, 'q'), (2, 3, 3, 'X', 2, 2), (3, 2, 3, '12', 3.5, NULL), (4, NULL, 1, 'y', NULL, 'Q')",
            "CREATE INDEX ta ON t(a)", "CREATE INDEX tca ON t(c, a)", "CREATE INDEX ts ON t(s)",
            "CREATE TABLE u(k INTEGER, w INTEGER, a TEXT)", "INSERT INTO u VALUES (1, 100, '2'), (3, 300, '3'), (3, 301, 'x')", "CREATE INDEX uk ON u(k)",
            "CREATE VIEW tv AS SELECT * FROM t");
        return db;
    }

    [Theory]
    [InlineData("SELECT id, a, c FROM main.t WHERE id > 1")]
    [InlineData("SELECT id, a, c FROM main.t ORDER BY id DESC LIMIT 2")]
    [InlineData("SELECT id + 10 AS id, a + 1 AS a, c FROM main.t")]
    [InlineData("SELECT id, c AS a, a AS c FROM main.t")]
    [InlineData("SELECT DISTINCT 7 AS id, a, c FROM main.t")]
    [InlineData("SELECT 5 AS id, 2 AS a, 3 AS c UNION ALL SELECT 6, 3, 1")]
    [InlineData("SELECT max(id) AS id, a, c FROM main.t GROUP BY a, c")]
    [InlineData("SELECT w AS id, k AS a, k AS c FROM u")]
    [InlineData("SELECT * FROM main.t WHERE c = 3")]
    public void SourceNamedLikeAnIndexedTable_IgnoresThatTablesIndexes(string source)
    {
        using SqliteDifferentialPair db = CreateTables();
        foreach (string query in s_queries)
        {
            db.AssertSameRows(string.Format(CultureInfo.InvariantCulture, query, $"({source}) t"));
            db.AssertSameRows($"WITH t AS ({source}) " + string.Format(CultureInfo.InvariantCulture, query, "t"));
            db.AssertSameRows($"WITH t AS MATERIALIZED ({source}) " + string.Format(CultureInfo.InvariantCulture, query, "t"));
        }
    }

    public static IEnumerable<object[]> NestedSources()
    {
        foreach (string source in new[]
                 {
                     "(SELECT * FROM t LIMIT 9)", "(SELECT * FROM t)", "(SELECT t.* FROM t LIMIT 9)", "(SELECT * FROM (SELECT * FROM t LIMIT 9) LIMIT 9)",
                     "(SELECT * FROM tv LIMIT 9)", "tv", "(SELECT id, a, c, s, r, v FROM (SELECT * FROM t LIMIT 9))", "(SELECT * FROM t UNION ALL SELECT * FROM t WHERE id = 1)",
                     "(SELECT * FROM t JOIN (SELECT 1 AS one) LIMIT 9)", "(WITH q AS (SELECT * FROM t) SELECT * FROM q LIMIT 9)", "(SELECT DISTINCT * FROM t)",
                     "(SELECT * FROM t NATURAL JOIN (SELECT id, 9 AS extra FROM t) LIMIT 9)", "(SELECT * FROM (SELECT id, 8 AS extra FROM t) JOIN t USING (id) LIMIT 9)",
                 })
            yield return [source];
    }

    [Theory]
    [MemberData(nameof(NestedSources))]
    public void NestedSources_KeepColumnTypesAndCollations(string source)
    {
        using SqliteDifferentialPair db = CreateTables();
        foreach (string filter in new[]
                 {
                     "z.a = '2'", "z.a > '2'", "z.a IN ('2', '3')", "z.a BETWEEN '2' AND '2'", "z.id = '3'", "z.s = 12", "z.s = 'X'", "z.s IN ('X', 'Y')", "z.r = '1.5'", "z.r < '3'",
                     "z.v = '2'", "z.v = 2", "z.v = 'Q'", "'2' = z.a", "z.a = (SELECT '2')", "z.a IN (SELECT a FROM u)", "z.a IN (SELECT * FROM (SELECT a FROM u))",
                     "(SELECT a FROM t WHERE id = 1) = '2'", "'3' IN (SELECT a FROM " + source + ")", "EXISTS (SELECT 1 FROM u WHERE u.a = z.a)",
                 })
        {
            db.AssertSameRows($"SELECT z.id, z.a FROM {source} z WHERE {filter} ORDER BY 1, 2");
            db.AssertSameRows($"SELECT z.id, u.w FROM {source} z JOIN u ON u.k = z.c WHERE {filter} ORDER BY 1, 2");
            db.AssertSameRows($"WITH z AS (SELECT * FROM {source}) SELECT z.id, u.w FROM u LEFT JOIN z ON u.k = z.c AND {filter} ORDER BY 2, 1");
        }
        db.AssertSameRows($"SELECT z.id, u.w FROM {source} z JOIN u ON u.a = z.a ORDER BY 1, 2");
    }

    [Theory]
    [InlineData("SELECT id, row_number() OVER (PARTITION BY a ORDER BY id) FROM {0} ORDER BY 1")]
    [InlineData("SELECT id, rank() OVER (ORDER BY a) FROM {0} ORDER BY 1")]
    [InlineData("SELECT id, sum(c) OVER (PARTITION BY a ORDER BY id ROWS 1 PRECEDING) FROM {0} ORDER BY 1")]
    [InlineData("SELECT id, count(*) FILTER (WHERE a > 1) OVER (ORDER BY id) FROM {0} ORDER BY 1")]
    [InlineData("SELECT count(*) FILTER (WHERE a > 1), sum(c) FILTER (WHERE a = 3) FROM {0}")]
    [InlineData("SELECT id, dense_rank() OVER w FROM {0} WINDOW w AS (ORDER BY a DESC) ORDER BY 1")]
    [InlineData("SELECT id, lag(a, 1, 0) OVER (ORDER BY a, id) FROM {0} WHERE c IS NOT NULL ORDER BY 1")]
    [InlineData("SELECT id FROM {0} WHERE a LIKE '3%' ESCAPE '!' ORDER BY 1")]
    [InlineData("SELECT id, a FROM {0} ORDER BY row_number() OVER (ORDER BY a DESC, id)")]
    [InlineData("SELECT z.id, u.w, rank() OVER (PARTITION BY z.a ORDER BY u.w) FROM {0} JOIN u ON u.k = z.a ORDER BY 1, 2")]
    [InlineData("SELECT id, (SELECT max(w) FROM u WHERE u.k = z.a) FROM {0} ORDER BY 1")]
    public void RenamedColumns_AreReadThroughWindowsAndFilters(string query)
    {
        using SqliteDifferentialPair db = CreateTables();
        foreach (string source in new[]
                 {
                     "SELECT id, c AS a, a AS c FROM t", "SELECT id, c AS a, a AS c FROM t WHERE id < 4", "SELECT id, c + 0 AS a, a AS c FROM t",
                     "SELECT id, c AS a, a AS c FROM t LIMIT 9", "SELECT id, c AS a, a AS c FROM tv",
                 })
        {
            db.AssertSameRows(string.Format(CultureInfo.InvariantCulture, query, $"({source}) z"));
            db.AssertSameRows($"WITH z AS ({source}) " + string.Format(CultureInfo.InvariantCulture, query, "z"));
        }
    }

    [Theory]
    [InlineData("SELECT * FROM t NATURAL JOIN (SELECT id, 9 AS extra FROM t)")]
    [InlineData("SELECT * FROM t JOIN (SELECT id, 9 AS extra FROM t) USING (id)")]
    [InlineData("SELECT * FROM (SELECT id, 8 AS extra FROM t) JOIN t USING (id)")]
    [InlineData("SELECT * FROM (SELECT id, a FROM t) JOIN (SELECT id, c FROM t WHERE id > 1) USING (id)")]
    [InlineData("SELECT * FROM (SELECT id, a FROM t) LEFT JOIN (SELECT id, c FROM t WHERE id > 1) USING (id)")]
    [InlineData("SELECT * FROM (SELECT id, a FROM t) NATURAL LEFT JOIN (SELECT id, c FROM t WHERE id > 1) NATURAL JOIN (SELECT id, s FROM t)")]
    [InlineData("SELECT id, count(*) FROM t JOIN (SELECT id FROM t) USING (id) GROUP BY id")]
    [InlineData("SELECT * FROM (SELECT * FROM t JOIN (SELECT id, 9 AS extra FROM t) USING (id)) WHERE a = '2'")]
    public void UnnamedSubqueries_JoinOnSharedColumns(string query)
    {
        using SqliteDifferentialPair db = CreateTables();
        db.AssertSameRowsUnordered(query);
        db.AssertSameRowsUnordered($"SELECT count(*) FROM ({query})");
    }

    [Theory]
    [InlineData("WITH b AS (SELECT * FROM q), q AS (SELECT 1 AS one) SELECT * FROM b")]
    [InlineData("WITH b AS (SELECT * FROM q), q AS (SELECT * FROM p WHERE x > 1), p(x) AS (VALUES (1), (2), (3)) SELECT * FROM b JOIN p USING (x)")]
    [InlineData("WITH p AS (SELECT max(n) AS m FROM q), q(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM q WHERE n < 4) SELECT m FROM p")]
    [InlineData("WITH t AS (SELECT 9 AS id, 8 AS a) SELECT t.* FROM t")]
    [InlineData("WITH t AS (SELECT 9 AS id, 8 AS a) SELECT t.a, q.a FROM t JOIN t q ON q.id = t.id")]
    [InlineData("WITH t AS (SELECT 9 AS id), u AS (SELECT id + 1 AS k FROM t) SELECT * FROM t, u")]
    [InlineData("WITH u AS (SELECT * FROM t), t AS (SELECT 1 AS one) SELECT * FROM t")]
    [InlineData("WITH RECURSIVE t(id) AS (SELECT 1 UNION ALL SELECT id + 1 FROM t WHERE id < 5) SELECT id FROM t ORDER BY id")]
    [InlineData("WITH RECURSIVE t AS (SELECT 1 AS a UNION SELECT a + 1 FROM t WHERE a < 5) SELECT sum(a), count(*) FROM t")]
    [InlineData("SELECT id, (WITH t AS (SELECT 7 AS a) SELECT a FROM t) FROM t ORDER BY id")]
    [InlineData("WITH t AS (SELECT 1 AS a) SELECT (WITH t AS (SELECT 2 AS a) SELECT a FROM t), a FROM t")]
    [InlineData("WITH t AS (SELECT 5 AS a) SELECT count(*) FROM tv")]
    [InlineData("WITH t AS (SELECT 5 AS a) SELECT * FROM t WHERE a IN (SELECT a FROM t) AND a NOT IN (SELECT a FROM main.t WHERE a IS NOT NULL)")]
    [InlineData("WITH t AS (SELECT 5 AS a UNION ALL SELECT 4) SELECT a FROM t UNION SELECT a FROM main.t ORDER BY 1")]
    [InlineData("SELECT * FROM (WITH t AS (SELECT 5 AS a) SELECT * FROM t) JOIN t ON t.id = 1")]
    [InlineData("WITH tv AS (SELECT 5 AS a) SELECT * FROM tv")]
    public void CommonTableNamedLikeACatalogTable_HidesIt(string query)
    {
        using SqliteDifferentialPair db = CreateTables();
        db.AssertSameRows(query);
    }

    [Fact]
    public void CommonTableNamedLikeACatalogTable_IsReadByWritesAndViews()
    {
        using SqliteDifferentialPair db = CreateTables();
        db.Exec(
            "WITH t AS (SELECT 10 AS id, 11 AS a) INSERT INTO t(id, a) SELECT id, a FROM t",
            "WITH t AS (SELECT 10 AS id) UPDATE t SET c = 55 WHERE id IN (SELECT id FROM t)",
            "WITH u AS (SELECT 3 AS k) UPDATE t SET s = 'joined' FROM u WHERE u.k = t.id",
            "WITH u AS (SELECT 2 AS k) DELETE FROM t WHERE id IN (SELECT k FROM u)",
            "CREATE VIEW shadowing AS WITH u AS (SELECT 4 AS k) SELECT k FROM u",
            "CREATE TABLE copy AS WITH t AS (SELECT 77 AS only) SELECT * FROM t");
        db.AssertSameRows("SELECT * FROM t ORDER BY id");
        db.AssertSameRows("SELECT * FROM shadowing");
        db.AssertSameRows("SELECT k, id FROM shadowing JOIN t ON t.id = k");
        db.AssertSameRows("WITH u AS (SELECT 1 AS z) SELECT * FROM shadowing, u");
        db.AssertSameRows("SELECT * FROM copy");
        db.AssertIntegrityOk();
    }

    [Theory]
    [InlineData("WITH b AS (SELECT * FROM q), q AS (SELECT * FROM b) SELECT * FROM b", "b")]
    [InlineData("WITH b AS (SELECT 1 FROM q), q AS (SELECT 1 FROM r), r AS (SELECT 1 FROM b) SELECT * FROM b", "b")]
    [InlineData("WITH t AS (SELECT * FROM t) SELECT * FROM t", "t")]
    [InlineData("WITH z AS (SELECT * FROM z) SELECT * FROM z", "z")]
    public void CommonTablesReadingEachOther_FailInsteadOfRecursing(string query, string circularTable)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth("CREATE TABLE t(id INTEGER PRIMARY KEY)");
        harness.AssertSameError(query, "circular reference: " + circularTable);
    }

    [Theory]
    [InlineData("SELECT t.id, z.id FROM t JOIN t z ON t.id = z.id WHERE t.a = '2' ORDER BY 1, 2")]
    [InlineData("SELECT t.id, z.id FROM t JOIN t z ON t.c = z.c WHERE z.a = '2' AND t.a > '1' ORDER BY 1, 2")]
    [InlineData("SELECT t.id, z.id FROM t z JOIN t ON t.c = z.c WHERE t.s = 12 OR z.s = 12 ORDER BY 1, 2")]
    [InlineData("SELECT x.id, y.id FROM t x LEFT JOIN t y ON y.a = '2' AND x.c = y.c WHERE x.a IN ('2', '3') ORDER BY 1, 2")]
    [InlineData("WITH p(x) AS (VALUES (1), (2), (3)), q AS (SELECT * FROM p WHERE x > 1) SELECT * FROM q JOIN p ON p.x = q.x ORDER BY 1")]
    [InlineData("WITH p(x) AS (VALUES (1), (2), (3)), q AS (SELECT * FROM p WHERE x > 1) SELECT * FROM t WHERE id IN (SELECT x FROM q) ORDER BY 1")]
    [InlineData("WITH q AS (SELECT * FROM t WHERE id > 1), r AS (SELECT * FROM q) SELECT r.id, u.w FROM r JOIN u ON u.k = r.c JOIN q ON q.id = r.id ORDER BY 1, 2")]
    public void SelfJoinsAndChainedCommonTables_ReadTheRightColumns(string query)
    {
        using SqliteDifferentialPair db = CreateTables();
        db.AssertSameRows(query);
    }

    [Theory]
    [InlineData("WITH p AS (SELECT 1 AS x), q AS (SELECT x FROM p) SELECT (WITH p AS (SELECT 9 AS x) SELECT q.x || p.x FROM q, p)")]
    [InlineData("WITH p AS (SELECT 1 AS x), q AS (SELECT x FROM p) SELECT * FROM (WITH p AS (SELECT 9 AS x) SELECT q.x AS y, p.x AS z FROM q, p), p")]
    [InlineData("WITH q AS (SELECT 5 AS id) SELECT q.id, z.id FROM t q, q z ORDER BY 1")]
    [InlineData("WITH q AS (SELECT 5 AS id) SELECT q.id, z.id FROM (SELECT 1 AS id) q, q z")]
    [InlineData("WITH a AS (WITH b AS (SELECT 1 AS x) SELECT x FROM b), c AS (WITH b AS (SELECT x + 1 AS x FROM a) SELECT x FROM b) SELECT * FROM a, c")]
    [InlineData("WITH a AS (SELECT 1 AS x), r AS (WITH b AS (SELECT x FROM a) SELECT x FROM b UNION ALL SELECT x + 1 FROM r WHERE x < 4) SELECT x FROM r ORDER BY x")]
    [InlineData("SELECT k, id FROM (WITH q AS (SELECT 4 AS k) SELECT k FROM q) JOIN t ON t.id = k")]
    [InlineData("SELECT k FROM (SELECT k FROM (SELECT id + 1 AS k FROM t)) WHERE k > 2 ORDER BY k")]
    public void NestedCommonTables_KeepTheirOwnScope(string query)
    {
        using SqliteDifferentialPair db = CreateTables();
        db.AssertSameRows(query);
    }

    [Fact]
    public void WritesWithNestedAndRecursiveCommonTables()
    {
        using SqliteDifferentialPair db = CreateTables();
        db.Exec(
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 2) UPDATE t SET c = c + 100 WHERE id IN (SELECT n FROM r)",
            "WITH a AS (SELECT 3 AS n), b AS (WITH x AS (SELECT n FROM a) SELECT n FROM x) UPDATE t SET v = (SELECT n FROM b) WHERE id = (SELECT n FROM b)",
            "WITH a AS (SELECT 3 AS n) UPDATE t SET r = (WITH b AS (SELECT n + 1 AS m FROM a) SELECT m FROM b) WHERE id = 1",
            "WITH RECURSIVE r(n) AS (SELECT 4 UNION ALL SELECT n + 1 FROM r WHERE n < 9) DELETE FROM t WHERE EXISTS (SELECT 1 FROM r WHERE r.n = t.id)",
            "WITH RECURSIVE r(n) AS (SELECT 20 UNION ALL SELECT n + 1 FROM r WHERE n < 23) INSERT INTO t(id, a) SELECT n, n * 2 FROM r",
            "WITH RECURSIVE r(n) AS (SELECT 20 UNION ALL SELECT n + 1 FROM r WHERE n < 21) UPDATE t SET s = 'r' || r.n FROM r WHERE r.n = t.id");
        db.AssertSameRows("SELECT * FROM t ORDER BY id");
        db.AssertIntegrityOk();
    }
}
