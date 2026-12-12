using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CompoundAndCorrelationDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public CompoundAndCorrelationDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE n(x TEXT COLLATE NOCASE, y TEXT, r TEXT COLLATE RTRIM)",
            "INSERT INTO n VALUES ('A', 'A', 'p'), ('b', 'b', 'q '), ('B', 'B', 'q'), (NULL, NULL, NULL)",
            "CREATE TABLE t(id INTEGER PRIMARY KEY, i INTEGER, s TEXT, z REAL, o)",
            "INSERT INTO t VALUES (1, 1, '1', 1.0, '1'), (2, 2, '02', 2.5, 2), (3, NULL, 'x', NULL, NULL)");
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> CompoundQueries()
    {
        foreach (string op in new[] { "UNION", "UNION ALL", "INTERSECT", "EXCEPT" })
        {
            yield return [$"SELECT count(*) FROM (SELECT x FROM n {op} SELECT 'a')"];
            yield return [$"SELECT count(*) FROM (SELECT 'a' {op} SELECT x FROM n)"];
            yield return [$"SELECT count(*) FROM (SELECT y FROM n {op} SELECT x FROM n)"];
            yield return [$"SELECT count(*) FROM (SELECT x FROM n {op} SELECT y FROM n)"];
            yield return [$"SELECT count(*) FROM (SELECT r FROM n {op} SELECT 'q  ')"];
            yield return [$"SELECT count(*) FROM (SELECT y COLLATE NOCASE FROM n {op} SELECT 'B')"];
            yield return [$"SELECT count(*) FROM (SELECT x, y FROM n {op} SELECT 'a', 'A')"];
            yield return [$"SELECT count(*) FROM (SELECT x FROM n {op} SELECT 'a' {op} SELECT 'C')"];
            yield return [$"SELECT lower(x) FROM (SELECT x FROM n {op} SELECT 'a' UNION SELECT 'A')"];
            yield return [$"SELECT count(*) FROM n WHERE 'a' IN (SELECT x FROM n {op} SELECT 'zz')"];
        }
    }

    [Theory]
    [MemberData(nameof(CompoundQueries))]
    public void SetOperations_UseTheColumnCollation(string sql) => _db.AssertSameRowsUnordered(sql);

    public static IEnumerable<object[]> AffinityQueries()
    {
        foreach (string column in new[] { "i", "s", "z", "o", "id" })
        {
            foreach (string op in new[] { "=", "<", ">=", "<>" })
            {
                yield return [$"SELECT id, (SELECT count(*) FROM (SELECT '1' AS v UNION ALL SELECT 2 UNION ALL SELECT '2.5') q WHERE t.{column} {op} q.v) FROM t"];
                yield return [$"SELECT id, (SELECT count(*) FROM (SELECT '1' AS v UNION ALL SELECT 2 UNION ALL SELECT '2.5') q WHERE q.v {op} t.{column}) FROM t"];
                yield return [$"SELECT id, EXISTS (SELECT '1' AS v WHERE t.{column} {op} '1') FROM t"];
            }

            yield return [$"SELECT id, (SELECT count(*) FROM (SELECT '1' AS v) WHERE t.{column} = v) FROM t"];
            yield return [$"SELECT id FROM t WHERE {column} IN (SELECT '1' UNION SELECT '2')"];
            yield return [$"SELECT id, t.{column} IN (SELECT q.v FROM (SELECT '1' AS v UNION SELECT '2.5') q WHERE q.v <= t.{column}) FROM t"];
            yield return [$"SELECT id, (SELECT typeof(t.{column}) || typeof(v) FROM (SELECT t.{column} AS v)) FROM t"];
            yield return [$"SELECT id, (SELECT max(v) FROM (SELECT t.{column} AS v UNION SELECT '1')) FROM t"];
        }
    }

    [Theory]
    [MemberData(nameof(AffinityQueries))]
    public void CorrelatedColumns_KeepTheirAffinity(string sql) => _db.AssertSameRowsUnordered(sql);

    [Theory]
    [InlineData("WITH RECURSIVE c(n) AS (SELECT 1 UNION SELECT (n * 2) % 7 FROM c) SELECT n FROM c")]
    [InlineData("WITH RECURSIVE c(n) AS (SELECT 1 UNION SELECT n + 1 FROM c WHERE n < 5) SELECT n FROM c")]
    [InlineData("WITH RECURSIVE c(n) AS (SELECT 1 UNION SELECT n + 1 FROM c) SELECT n FROM c LIMIT 5")]
    [InlineData("WITH RECURSIVE e(a, b) AS (VALUES (1, 2), (2, 3), (3, 1), (3, 4)), r(x) AS (SELECT 1 UNION SELECT b FROM e JOIN r ON a = x) SELECT x FROM r")]
    [InlineData("WITH RECURSIVE c(a, b) AS (SELECT 1, 'x' UNION SELECT a + 1, 'x' FROM c WHERE a < 3) SELECT count(*), max(a) FROM c")]
    public void RecursiveUnion_RemovesDuplicates(string sql) => _db.AssertSameRowsUnordered(sql);

    public static IEnumerable<object[]> RecursiveSources()
    {
        foreach (string op in new[] { "UNION", "UNION ALL" })
        {
            string graph = "WITH RECURSIVE e(a, b) AS (VALUES (1, 2), (2, 3), (3, 4), (2, 5)), r(x, d) AS (SELECT 1, 0 " + op;
            yield return [$"{graph} SELECT e.b, r.d + 1 FROM r JOIN e ON e.a = r.x) SELECT * FROM r"];
            yield return [$"{graph} SELECT e.b, r.d + 1 FROM e, r WHERE e.a = r.x) SELECT * FROM r"];
            yield return [$"{graph} SELECT q.b, r.d + 1 FROM r JOIN (SELECT a, b FROM e WHERE b <> 5) q ON q.a = r.x) SELECT * FROM r"];
            yield return [$"{graph} SELECT v.b, r.d + 1 FROM r JOIN edge_view v ON v.a = r.x) SELECT * FROM r"];
            yield return [$"{graph} SELECT b.b, r.d + 1 FROM r JOIN e a ON a.a = r.x JOIN e b ON b.a = a.b) SELECT * FROM r"];
            yield return [$"{graph} SELECT e.b, r.d + 1 FROM r LEFT JOIN e ON e.a = r.x WHERE r.x IS NOT NULL) SELECT * FROM r"];
            yield return [$"{graph} SELECT g.b, r.d + 1 FROM r JOIN edges g ON g.a = r.x AND g.b < 5) SELECT * FROM r"];
            yield return [$"{graph} SELECT g.b, r.d + 1 FROM r JOIN edges g ON g.a = r.x) SELECT r.x, count(*) FROM r GROUP BY r.x"];
            yield return [$"{graph} SELECT x + 1, d + 1 FROM r WHERE x < 4 AND EXISTS (SELECT 1 FROM edges WHERE a = x)) SELECT * FROM r"];
            yield return [$"{graph} SELECT (SELECT min(b) FROM edges WHERE a = x), d + 1 FROM r WHERE x < 4) SELECT * FROM r"];
            yield return [$"{graph} SELECT e.b, r.d + 1 FROM r JOIN e ON e.a = r.x ORDER BY 2 DESC) SELECT * FROM r"];
        }
    }

    [Theory]
    [MemberData(nameof(RecursiveSources))]
    public void RecursiveTerm_MayJoinAnySource(string sql)
    {
        _db.Exec(
            "CREATE TABLE edges(a, b)",
            "INSERT INTO edges VALUES (1, 2), (2, 3), (3, 4), (2, 5)",
            "CREATE VIEW edge_view AS SELECT a, b FROM edges WHERE b <> 5");
        _db.AssertSameRowsUnordered(sql);
    }

    [Fact]
    public void InvalidQueries_FailLikeSqlite()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a, b)",
            "INSERT INTO t VALUES(1, 2)",
            "SELECT a FROM t HAVING a > 0",
            "SELECT count(*) FROM t HAVING count(*) > 0",
            "SELECT a FROM t WHERE count(a) > 0",
            "SELECT a FROM t WHERE a = 1 GROUP BY count(*)",
            "SELECT a FROM t ORDER BY a COLLATE nosuch",
            "SELECT a = 'x' COLLATE nosuch FROM t",
            "CREATE TABLE u(a COLLATE nosuch)",
            "CREATE INDEX i ON t(a COLLATE nosuch)",
            "WITH q AS (SELECT 1), q AS (SELECT 2) SELECT * FROM q",
            "SELECT * FROM t INDEXED BY nosuch",
            "SELECT count(*) FROM t");

    [Theory]
    [InlineData("SELECT x'1z'")]
    [InlineData("SELECT x'123'")]
    public void MalformedBlobLiterals_AreRejected(string sql)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.AssertBothFail(sql);
    }
}
