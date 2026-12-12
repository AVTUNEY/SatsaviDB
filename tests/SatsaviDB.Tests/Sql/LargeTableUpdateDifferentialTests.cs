using System.Globalization;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class LargeTableUpdateDifferentialTests
{
    private const string LongText = "0123456789012345678901234567890123456789012345678901234567890123456789";

    private static string Fill(int rows)
        => "WITH RECURSIVE s(v) AS (SELECT 1 UNION ALL SELECT v + 1 FROM s WHERE v < " + rows.ToString(CultureInfo.InvariantCulture) +
           ") INSERT INTO u SELECT v, v % 7, NULL FROM s";

    private static void Same(int rows, string schema, params string[] updates)
    {
        var statements = new List<string> { "CREATE TABLE u(id INTEGER PRIMARY KEY, a INTEGER, c)" };
        if (schema.Length > 0)
            statements.Add(schema);
        statements.Add(Fill(rows));
        foreach (string update in updates)
        {
            statements.Add(update);
            statements.Add("SELECT changes(), count(*), count(c), sum(length(c)), sum(a), min(id), max(id) FROM u");
        }
        statements.Add("SELECT id, a, c FROM u ORDER BY id LIMIT 50 OFFSET " + (rows / 2).ToString(CultureInfo.InvariantCulture));
        statements.Add("PRAGMA integrity_check");
        SqliteScriptDifferential.AssertSameTranscript([.. statements]);
    }

    [Theory]
    [InlineData(150, "")]
    [InlineData(240, "")]
    [InlineData(3000, "")]
    [InlineData(3000, "CREATE INDEX i ON u(a)")]
    [InlineData(3000, "CREATE INDEX i ON u(c)")]
    [InlineData(3000, "CREATE INDEX i ON u(a, c)")]
    public void RowsThatGrow_AreAllUpdated(int rows, string schema)
        => Same(rows, schema,
            "UPDATE u SET c = 5",
            "UPDATE u SET c = 'a' || c || a",
            $"UPDATE u SET c = '{LongText}' || id",
            $"UPDATE u SET c = c || c, a = a + 1 WHERE a <> 3",
            "UPDATE u SET c = NULL",
            $"UPDATE u SET c = '{LongText}' WHERE a IN (1, 2, 5)",
            "DELETE FROM u WHERE a = 2",
            "UPDATE u SET c = hex(zeroblob(700)) WHERE id % 3 = 0",
            "UPDATE u SET c = (SELECT max(id) FROM u) || c");

    [Fact]
    public void RowsThatGrow_AreAllUpdatedByTriggersCascadesAndJoins()
        => SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = 1", "CREATE TABLE u(id INTEGER PRIMARY KEY, a INTEGER, c)", Fill(1500),
            "CREATE TABLE k(id INTEGER PRIMARY KEY, n REFERENCES p(n) ON UPDATE CASCADE, pad)", "CREATE TABLE p(n PRIMARY KEY)",
            "INSERT INTO p VALUES (0), (1), (2), (3), (4), (5), (6)", "INSERT INTO k SELECT id, a, NULL FROM u",
            $"UPDATE p SET n = '{LongText}' || n", "SELECT count(*), sum(length(n)), count(DISTINCT n) FROM k",
            $"UPDATE u SET c = '{LongText}' || v.a FROM u AS v WHERE v.id = u.id", "SELECT changes(), count(c), sum(length(c)) FROM u",
            "CREATE TABLE log(id)", "CREATE TRIGGER grow AFTER UPDATE OF a ON u BEGIN INSERT INTO log VALUES (new.id); UPDATE u SET c = c || c WHERE id = new.id; END",
            "UPDATE u SET a = a + 1", "SELECT count(*), sum(length(c)), sum(a) FROM u", "SELECT count(*), count(DISTINCT id) FROM log", "PRAGMA integrity_check");
}
