using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CorrelatedJoinSubqueryDifferentialTests
{
    private static readonly string[] Schema =
    [
        "CREATE TABLE a(id INTEGER PRIMARY KEY, x, y, s TEXT)",
        "INSERT INTO a VALUES (1, 1, 1, 'A'), (2, 2, 3, 'b'), (3, NULL, 2, 'a'), (4, 3, NULL, NULL), (5, 1, 3, 'B'), (6, '1', 1, 'c')",
        "CREATE TABLE c(id, x, y, s TEXT)",
        "INSERT INTO c VALUES (1, 1, 1, 'a'), (2, 1, 3, 'A'), (3, 2, 3, 'b'), (4, NULL, 1, 'B'), (5, 3, NULL, NULL), " +
        "(6, 2, 2, 'c'), (7, 1, 3, 'a'), (8, '1', 2, 'b'), (9, 3, 3, 'C'), (NULL, 2, 1, 'a')",
        "CREATE TABLE d(id, x, y, s TEXT COLLATE NOCASE)",
        "INSERT INTO d SELECT * FROM c",
    ];

    public static IEnumerable<object[]> ReadQueries()
    {
        yield return ["SELECT id, EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y AND q.y = 3) FROM a ORDER BY id"];
        yield return ["SELECT id FROM a WHERE NOT EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y AND q.y = 3) ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.id = p.id WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT sum(q.y) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT max(q.s) FROM c p JOIN c q ON q.x = p.x WHERE p.x = a.x) FROM a ORDER BY id"];
        yield return ["SELECT id FROM a WHERE a.x IN (SELECT q.x FROM c p JOIN c q ON q.id = p.id WHERE p.y = a.y) ORDER BY id"];
        yield return ["SELECT id FROM a WHERE a.x NOT IN (SELECT q.x FROM c p JOIN c q ON q.id = p.id WHERE p.y = a.y) ORDER BY id"];
        yield return ["SELECT id, a.x IN (SELECT q.x FROM c q WHERE q.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT q.id FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y ORDER BY q.id LIMIT 1 OFFSET 1) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM (SELECT q.id FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y LIMIT 2 OFFSET 1)) FROM a ORDER BY id"];
        yield return ["SELECT id, EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y LIMIT 1 OFFSET 2) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p LEFT JOIN c q ON q.x = p.x AND q.y = 3 WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, EXISTS (SELECT 1 FROM c p LEFT JOIN c q ON q.x = p.x AND q.y = 3 WHERE p.y = a.y AND q.id IS NULL) FROM a ORDER BY id"];
        yield return ["SELECT id, EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x AND q.y = a.x WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x AND q.y > a.y WHERE p.id <= a.id) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.y IN (1, 3) WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.s = p.s COLLATE NOCASE WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM d p JOIN d q ON q.s = p.s WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.s = a.s WHERE p.s = q.s) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.s WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x JOIN c r ON r.id = q.y WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y AND " +
                      "EXISTS (SELECT 1 FROM c r JOIN c t ON t.x = r.x WHERE r.id = q.id AND t.y = a.x)) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y AND q.s = 'a') FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x AND q.s LIKE 'A%' WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x AND q.y BETWEEN 2 AND 3 WHERE p.y = a.y) FROM a ORDER BY id"];
        yield return ["SELECT p.id, (SELECT count(*) FROM c q JOIN c r ON r.x = q.x WHERE q.y = p.y) FROM c p ORDER BY p.id"];
    }

    [Theory]
    [MemberData(nameof(ReadQueries))]
    public void CorrelatedJoinSubquery_MatchesSqlite(string query)
        => SqliteScriptDifferential.AssertSameTranscript([.. Schema, query, query]);

    [Fact]
    public void TriggerInsertingInnerRowsBetweenOuterRows_MatchesSqlite()
        => AssertSameTranscriptWithoutAutomaticIndex(
        [
            .. Schema,
            "CREATE TRIGGER a_s AFTER UPDATE OF s ON a BEGIN INSERT INTO c VALUES (100 + NEW.id, NEW.x, NEW.y, 'trig'); END",
            "UPDATE a SET s = (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y)",
            "SELECT id, s FROM a ORDER BY id",
            "UPDATE a SET s = (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y AND q.s = 'trig')",
            "SELECT id, s FROM a ORDER BY id",
            "SELECT count(*) FROM c",
        ]);

    [Theory]
    [InlineData("DELETE FROM c WHERE id = NEW.aid")]
    [InlineData("UPDATE c SET x = NEW.n WHERE id = NEW.aid")]
    [InlineData("UPDATE c SET x = 1 WHERE x = NEW.n")]
    [InlineData("INSERT INTO c VALUES (NEW.id + 100, 1, NEW.n, 'log')")]
    public void TriggerChangingInnerRowsBetweenOuterRows_MatchesSqlite(string action)
        => AssertSameTranscriptWithoutAutomaticIndex(
        [
            .. Schema,
            "CREATE TABLE log(id INTEGER PRIMARY KEY, aid, n)",
            $"CREATE TRIGGER log_ins AFTER INSERT ON log BEGIN {action}; END",
            "INSERT INTO log(aid, n) SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y) FROM a ORDER BY id",
            "SELECT aid, n FROM log ORDER BY id",
            "SELECT id, x, y FROM c ORDER BY id",
        ]);

    [Fact]
    public void StatementModifyingInnerTable_MatchesSqlite()
        => AssertSameTranscriptWithoutAutomaticIndex(
        [
            .. Schema,
            "UPDATE c SET y = (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = c.y)",
            "SELECT id, x, y FROM c ORDER BY id",
            "UPDATE c SET x = (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = c.y)",
            "SELECT id, x, y FROM c ORDER BY id",
            "UPDATE c SET x = x + 1 WHERE (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = c.y) > 1",
            "SELECT id, x, y FROM c ORDER BY id",
            "DELETE FROM c WHERE NOT EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x WHERE p.id = c.id AND q.id <> c.id)",
            "SELECT id, x, y FROM c ORDER BY id",
            "INSERT INTO c SELECT id + 20, x, y, s FROM a WHERE EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y)",
            "SELECT id, x, y FROM c ORDER BY id",
        ]);

    private static void AssertSameTranscriptWithoutAutomaticIndex(string[] statements)
    {
        using var harness = new SqliteDifferentialHarness();
        using (var pragma = harness.Sqlite.CreateCommand())
        {
            pragma.CommandText = "PRAGMA automatic_index = OFF";
            pragma.ExecuteNonQuery();
        }

        SqliteScriptDifferential.AssertSameTranscriptOn(harness, statements);
    }

    [Fact]
    public void InnerTableChangedBetweenExecutions_MatchesSqlite()
    {
        const string query = "SELECT id, (SELECT count(*) FROM c p JOIN c q ON q.x = p.x WHERE p.y = a.y) FROM a ORDER BY id";
        SqliteScriptDifferential.AssertSameTranscript(
        [
            .. Schema,
            query,
            "INSERT INTO c VALUES (50, 1, 1, 'n')",
            query,
            "BEGIN",
            query,
            "SAVEPOINT s",
            "UPDATE c SET x = 2 WHERE x = 1",
            query,
            "ROLLBACK TO s",
            query,
            "DELETE FROM c WHERE y = 3",
            query,
            "ROLLBACK",
            query,
        ]);
    }

    [Fact]
    public void TempInnerTable_MatchesSqlite()
        => SqliteScriptDifferential.AssertSameTranscript(
        [
            .. Schema,
            "CREATE TEMP TABLE tc AS SELECT * FROM c",
            "SELECT id, (SELECT count(*) FROM tc p JOIN tc q ON q.x = p.x WHERE p.y = a.y) FROM a ORDER BY id",
            "UPDATE tc SET y = (SELECT count(*) FROM tc p JOIN tc q ON q.x = p.x WHERE p.y = tc.y)",
            "SELECT id, x, y FROM tc ORDER BY id",
        ]);

    [Fact]
    public void RetainedHashBuild_MatchesRebuildAndStandaloneExecution()
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Schema);
        string[] innerQueries =
        [
            "SELECT count(*) FROM c p JOIN c q ON q.x = p.x{1} WHERE p.y = {0}",
            "SELECT count(*) FROM c p LEFT JOIN c q ON q.x = p.x AND q.y = 3{1} WHERE p.y = {0}",
            "SELECT EXISTS (SELECT 1 FROM c p JOIN c q ON q.x = p.x{1} WHERE p.y = {0} AND q.y = 3)",
            "SELECT sum(q.id) FROM c p JOIN c q ON q.id = p.id{1} WHERE p.x = {0}",
        ];
        foreach (string inner in innerQueries)
        {
            string retained = string.Format(inner, "a.y", "");
            string rebuilt = string.Format(inner, "a.y", " AND (q.y IS q.y + 0 * a.id OR q.y IS NULL)");
            if (inner.Contains("p.x = {0}", StringComparison.Ordinal))
            {
                retained = string.Format(inner, "a.x", "");
                rebuilt = string.Format(inner, "a.x", " AND (q.y IS q.y + 0 * a.id OR q.y IS NULL)");
            }

            List<string[]> outer = DbHelper.Query(harness.Satsavi, "SELECT id, quote(x), quote(y) FROM a ORDER BY id");
            var standalone = new List<string>();
            foreach (string[] row in outer)
            {
                string literal = inner.Contains("p.x = {0}", StringComparison.Ordinal) ? row[1] : row[2];
                standalone.Add(row[0] + "|" + (DbHelper.Scalar(harness.Satsavi, string.Format(inner, literal, "")) ?? "null"));
            }

            List<string> RunCorrelated(string subquery) => DbHelper.Query(
                    harness.Satsavi, $"SELECT id, ({subquery}) FROM a ORDER BY id")
                .Select(row => row[0] + "|" + row[1]).ToList();

            List<string> sqlite = harness.QuerySqlite($"SELECT id, ({retained}) FROM a ORDER BY id")
                .Select(row => row[0] + "|" + row[1]).ToList();
            Assert.Equal(sqlite, RunCorrelated(retained));
            Assert.Equal(sqlite, RunCorrelated(rebuilt));
            Assert.Equal(sqlite, standalone);
        }
    }

    [Theory]
    [InlineData("ON q.x = p.x", true)]
    [InlineData("ON q.x = p.x AND q.y = 3", true)]
    [InlineData("ON q.y IN (1, 3)", true)]
    [InlineData("ON q.x = p.x AND q.y = ?2", false)]
    [InlineData("ON q.x = p.x AND q.y = abs(?2)", true)]
    [InlineData("ON q.x = p.x AND q.y + ?2 > 0", false)]
    public void HashBuild_IsReusedOnlyWhenItReadsOnlyInnerRows(string on, bool reusable)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Schema);
        List<string[]> program = DbHelper.Query(
            harness.Satsavi, $"EXPLAIN SELECT count(*) FROM c p JOIN c q {on} WHERE p.y = ?1");
        string[] build = Assert.Single(program, row => row[1] == "BuildHashTable");
        Assert.Equal(reusable ? "1" : "0", build[6]);
    }
}
