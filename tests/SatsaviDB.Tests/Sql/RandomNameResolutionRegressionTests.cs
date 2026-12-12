using Xunit;

namespace SatsaviDB.Tests;

public sealed class RandomNameResolutionRegressionTests
{
    private static readonly string[] Tables =
    [
        "CREATE TABLE p(id INTEGER PRIMARY KEY, k TEXT UNIQUE, b UNIQUE, n TEXT COLLATE NOCASE UNIQUE)",
        "CREATE TABLE q(k INTEGER UNIQUE, z)",
        "CREATE TABLE c(id INTEGER PRIMARY KEY, a INTEGER, s TEXT COLLATE NOCASE, t TEXT, u)",
        "CREATE TABLE d(a INTEGER, j)",
        "CREATE TABLE w(x INTEGER, y TEXT, PRIMARY KEY (x, y))",
        "CREATE INDEX ca ON c(a, id)",
        "CREATE INDEX da ON d(a)",
        "INSERT INTO p VALUES (1, '2', 'a', 'A'), (2, '2.0', 2, 'b'), (3, 'a', '2', 'c'), (4, 'A', x'61', 'd')",
        "INSERT INTO q VALUES (1, 5), (2, 6), (3, 7)",
        "INSERT INTO c VALUES (7, 1, 'a', 'a', 'a'), (8, 2, 'A', '2', '2'), (9, NULL, NULL, NULL, 2), (10, 3, 'ab', 'b', 2.0)",
        "INSERT INTO d VALUES (2, 1), (3, 2), (9, 9)",
        "INSERT INTO w VALUES (3, 'a'), (-1, 'b'), (3, 'b'), (0, 'c')",
        "CREATE VIEW sums AS SELECT a + id AS total, t FROM c",
        "CREATE VIEW totals AS SELECT sums.total FROM sums",
    ];

    private static void Same(params string[] queries)
        => SqliteScriptDifferential.AssertSameTranscript([.. Tables, .. queries, "ANALYZE", .. queries]);

    [Fact]
    public void InSubqueries_ReturnOnlyTheOuterColumnsAndEachRowOnce()
        => Same(
            "SELECT * FROM c WHERE a IN (SELECT id FROM p) ORDER BY id",
            "SELECT id, a FROM c WHERE a IN (SELECT id FROM p) ORDER BY 1",
            "SELECT rowid, * FROM d WHERE EXISTS (SELECT 1 FROM q WHERE k = a) ORDER BY 1",
            "SELECT id FROM c WHERE a IN (SELECT k FROM p) ORDER BY 1",
            "SELECT id FROM c WHERE a IN (SELECT b FROM p) ORDER BY 1",
            "SELECT id FROM c WHERE s IN (SELECT k FROM p) ORDER BY 1",
            "SELECT id FROM c WHERE EXISTS (SELECT 1 FROM p WHERE k = s) ORDER BY 1",
            "SELECT id FROM c WHERE a IN (SELECT x FROM w) ORDER BY 1",
            "SELECT a AS id FROM c WHERE a IN (SELECT id FROM p) ORDER BY id DESC");

    [Fact]
    public void InSubqueries_KeepTheMeaningOfUnqualifiedNames()
        => Same(
            "SELECT id FROM c WHERE a IN (SELECT k FROM q WHERE rowid = 2)",
            "SELECT c.id FROM c WHERE a IN (SELECT id FROM p WHERE s = 'a') ORDER BY 1",
            "SELECT c.id FROM c WHERE EXISTS (SELECT 1 FROM p WHERE p.id = c.a AND s = 'a') ORDER BY 1",
            "SELECT id, (SELECT max(z) FROM q WHERE q.k < id - 6) FROM c WHERE a IN (SELECT id FROM p) ORDER BY 1",
            "WITH p AS (SELECT 2 AS id UNION ALL SELECT 2) SELECT * FROM c WHERE a IN (SELECT id FROM p)");

    [Fact]
    public void CompositeKeys_AreNotTreatedAsTheRowid()
        => Same(
            "SELECT x FROM w WHERE y > '0' ORDER BY x",
            "SELECT DISTINCT x FROM w ORDER BY x",
            "SELECT x, count(*) FROM w GROUP BY x ORDER BY x");

    [Fact]
    public void SubqueryColumns_AreFoundWithoutTheirTableName()
        => Same(
            "SELECT c.id, r FROM c JOIN (SELECT k + z AS r, k AS h FROM q) f ON h = c.a WHERE r > 6 ORDER BY 1",
            "SELECT n, c.id FROM (SELECT d.a AS n, j FROM d) f, c WHERE c.id > 8 ORDER BY 1, 2",
            "SELECT total(r), count(*) FROM c LEFT JOIN (SELECT k AS r FROM q WHERE z > 5) f ON r = c.a",
            "SELECT c.id FROM c, (SELECT a AS g, count(*) AS r FROM d GROUP BY a) f WHERE c.rowid NOT IN ('7.0') ORDER BY 1");

    [Fact]
    public void ViewsOverViews_ReadTheRightColumn()
        => Same(
            "SELECT * FROM totals ORDER BY 1",
            "SELECT * FROM totals WHERE total > 8 ORDER BY total DESC",
            "SELECT (SELECT count(*) FROM (SELECT t FROM sums WHERE sums.total > 8) f)");

    [Fact]
    public void RepeatedColumnNames_MeanTheFirstColumn()
        => Same(
            "SELECT j FROM (SELECT j, a AS j FROM d) f ORDER BY 1",
            "SELECT j FROM (SELECT j, a AS j FROM d LIMIT 5) f ORDER BY 1",
            "SELECT * FROM (SELECT j, a AS j FROM d) f WHERE j = 1",
            "SELECT \"j:1\" FROM (SELECT j, a AS j FROM d) f ORDER BY 1");

    [Fact]
    public void GroupKeys_MatchWithAndWithoutTheTableName()
        => Same(
            "SELECT count(*) * a FROM d x GROUP BY x.a ORDER BY 1",
            "SELECT count(x.a) * x.a FROM d x GROUP BY a ORDER BY 1",
            "SELECT s, count(*) FROM c GROUP BY s HAVING s LIKE 'a%' ORDER BY 2, 1",
            "SELECT t, min(a) FROM c GROUP BY t HAVING t NOT LIKE 'a%' ORDER BY 1");

    [Fact]
    public void ComparedSubqueryColumns_KeepTheirCollation()
        => Same(
            "SELECT count(*) FROM p JOIN (SELECT 'B' AS f FROM q) x ON x.f = p.n",
            "SELECT count(*) FROM p JOIN (SELECT 'B' AS f FROM q) x ON p.n = x.f",
            "SELECT id FROM p WHERE EXISTS (SELECT 1 FROM (SELECT ifnull(t, 'x') AS f FROM c) g LEFT JOIN q ON q.k = g.f WHERE g.f = p.n) ORDER BY 1",
            "SELECT count(*) FROM (SELECT id FROM p UNION SELECT s FROM c)",
            "SELECT count(*) FROM (SELECT z FROM q UNION SELECT s FROM c)");

    [Fact]
    public void ConvertedColumns_KeepTheirCollation()
        => Same(
            "SELECT count(*) FROM c x, c y WHERE CAST(x.s AS TEXT) = y.t",
            "SELECT count(*) FROM c x, c y WHERE +x.t = y.s",
            "SELECT count(*) FROM c GROUP BY CAST(s AS TEXT) ORDER BY 1",
            "SELECT id FROM c ORDER BY +s DESC, id",
            "SELECT count(DISTINCT +s) FROM c");

    [Fact]
    public void GroupKeysWithACollation_AreFoundInHaving()
        => Same("SELECT ifnull(a, 0), count(*) FROM c GROUP BY ifnull(a, 0) HAVING ifnull(a, 0) COLLATE BINARY > 1 ORDER BY 1",
            "SELECT id > '7.0', count(*) FROM c GROUP BY id > '7.0' HAVING id > '7.0'", "SELECT max(id) FROM c GROUP BY a HAVING a = '2.0'",
            "SELECT sum(w) FROM (SELECT CASE WHEN id BETWEEN '20' AND '1' THEN a ELSE id END AS w, count(*) AS a FROM c GROUP BY 1) f WHERE w");

    [Fact]
    public void DistinctSubqueries_KeepTheirRowsInsideOtherSubqueries()
        => Same(
            "SELECT count(g) FROM (SELECT f.a AS g FROM (SELECT DISTINCT id, ifnull(a, 1) AS a FROM c) f) h",
            "SELECT sum(g) FROM (SELECT f.a AS g FROM (SELECT DISTINCT id, ifnull(a, 1) AS a FROM c) f) h");

    [Fact]
    public void KeyLookups_DoNotChangeTheValuesTheyRead()
        => Same(
            "SELECT f.t, typeof(f.t) FROM (SELECT * FROM c) f WHERE EXISTS (SELECT 1 FROM p WHERE p.id = f.t)",
            "SELECT f.u, typeof(f.u) FROM (SELECT * FROM c) f WHERE EXISTS (SELECT 1 FROM p WHERE p.id = f.u) ORDER BY f.id",
            "SELECT id FROM c WHERE t IN (SELECT f.t FROM (SELECT * FROM c) f WHERE EXISTS (SELECT 1 FROM p WHERE p.id = f.t))");

    [Fact]
    public void AggregatesOnlyUsedInHaving_ReadTheirTable()
        => Same("SELECT c.s FROM d JOIN c ON c.a = d.a GROUP BY c.s HAVING count(c.a) = 1 ORDER BY 1",
            "SELECT d.j FROM d JOIN c ON c.a = d.a GROUP BY d.j HAVING max(c.id) > 8 ORDER BY 1");

    [Fact]
    public void RowidsOfJoinedTables_AreReadFromTheIndex()
        => Same(
            "SELECT x.s, max(y.id), count(y.id) FROM c x JOIN c y ON y.a = x.a GROUP BY x.s ORDER BY 1",
            "SELECT x.s, max(y.rowid) FROM d z JOIN c x ON x.a = z.a JOIN d y ON y.a = x.a GROUP BY x.s ORDER BY 1",
            "SELECT x.id, max(y.id) FROM c x JOIN c y ON y.a = x.a GROUP BY x.id ORDER BY 1",
            "SELECT x.s, count(*) FROM c x JOIN c y ON y.a = x.a GROUP BY x.s ORDER BY 1");

    [Fact]
    public void RowsReadFromTheRowidCache_GiveTheirOwnValues()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE one(id INTEGER)", "INSERT INTO one VALUES (80)", "CREATE TABLE m(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, s TEXT, r REAL)",
            "INSERT INTO m VALUES (1, 8, 3, '27', 1.5), (2, NULL, 11, NULL, 2.5), (3, 28, 40, 'A', 3.5)", "CREATE TABLE j(id INTEGER PRIMARY KEY, s TEXT, mid)",
            "INSERT INTO j VALUES (11, 'A', 3), (12, 'A', 1), (13, 'A', 3), (14, '27', 1), (15, 'A', 3), (16, 'x', 2), (17, 'A', 3)",
            "SELECT id FROM m WHERE EXISTS (SELECT 1 FROM j JOIN m y ON y.s = j.s LEFT JOIN one ON one.id = y.b WHERE y.a = m.a AND y.s LIKE 'a%')",
            "SELECT j.id, y.a, y.b, y.s, y.r, y.s LIKE 'a%', y.s LIKE '2%' FROM j JOIN m y ON y.id = j.mid ORDER BY j.id",
            "SELECT sum(y.a * y.b), sum(y.a + y.b), max(y.s), avg(y.r) FROM j JOIN m y ON y.id = j.mid",
            "SELECT j.s, sum(y.b), sum(y.a * y.b), count(y.s) FROM j JOIN m y ON y.id = j.mid GROUP BY j.s ORDER BY 1");

    [Fact]
    public void AggregatesOfOuterColumns_BelongToTheOuterQuery()
        => Same(
            "SELECT (SELECT max(c.a) FROM q) FROM c", "SELECT a, (SELECT sum(id) FROM q) FROM c GROUP BY a ORDER BY a", "SELECT a, (SELECT sum(id + z) FROM q) FROM c GROUP BY a ORDER BY a",
            "SELECT a FROM c GROUP BY a HAVING (SELECT max(id) FROM q) > 8 ORDER BY a", "SELECT a FROM c GROUP BY a ORDER BY (SELECT max(id) FROM q) DESC",
            "SELECT (SELECT (SELECT max(c.a) FROM q) FROM q) FROM c", "SELECT (SELECT count(DISTINCT c.s) FROM q), (SELECT sum(c.a) FILTER (WHERE c.id > 8) FROM q) FROM c",
            "SELECT a AS g, (SELECT z + sum(c.id) FROM q WHERE z = 5) AS w FROM c GROUP BY a HAVING w > 12 ORDER BY w DESC, g", "SELECT (SELECT count(*) FROM q) FROM c",
            "SELECT 1 FROM c WHERE (SELECT max(c.a) FROM q) > 0", "SELECT a FROM c ORDER BY (SELECT max(c.a) FROM q)", "DELETE FROM c WHERE id > (SELECT max(c.a) FROM q)", "UPDATE c SET a = (SELECT max(c.a) FROM q)", "SELECT * FROM (SELECT a, (SELECT sum(id) FROM q) AS w FROM c GROUP BY a) WHERE w > 8 ORDER BY a");

    [Fact]
    public void IndexesWithoutTheRowid_DoNotAnswerRowidFilters()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE r(id INTEGER, a INTEGER, c, s TEXT)", "INSERT INTO r VALUES (4, NULL, 4, 'ab'), (5, 0, 3, 'b'), (6, 2, 5, 'Ac')", "CREATE INDEX ri ON r(a, id, c)",
            "SELECT x.c FROM r x WHERE x.rowid <> '2' AND x.a >= 2", "SELECT min(x.a) FROM r x WHERE x.rowid > 1 AND x.a < 4", "SELECT x.a FROM r x WHERE x.rowid <= x.id AND x.a <= 1 UNION SELECT 5");

    [Theory]
    [InlineData("CREATE INDEX ri ON r(s DESC, c)")]
    [InlineData("CREATE INDEX ri ON r(s, c DESC)")]
    public void PrefixSearches_WorkOnDescendingIndexes(string index)
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE r(id INTEGER PRIMARY KEY, c, s TEXT)", "INSERT INTO r VALUES (4, 4, 'ab'), (5, 3, 'b'), (6, 5, 'Ac'), (7, 5, 'aB')", index,
            "SELECT id, ifnull(c, 2) FROM r x WHERE s LIKE 'a%' ORDER BY id", "SELECT count(*), max(c) FROM r WHERE s LIKE 'ab%'", "SELECT s FROM r WHERE s GLOB 'a*' ORDER BY s",
            "PRAGMA case_sensitive_like = 1", "SELECT id, ifnull(c, 2) FROM r x WHERE s LIKE 'a%' ORDER BY id");

    [Fact]
    public void NamesThatCannotBeResolved_AreReported()
        => Same(
            "SELECT x.* FROM c", "SELECT rowid FROM c, d", "SELECT x.a FROM c x, d x", "SELECT rowid FROM (SELECT a FROM d)",
            "SELECT * FROM d ORDER BY 1, 3", "SELECT a FROM d ORDER BY 2", "SELECT DISTINCT * FROM sums ORDER BY 3");
}
