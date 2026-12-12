using Xunit;

namespace SatsaviDB.Tests;

public sealed class JoinAccessDifferentialTests
{
    private static readonly string[] Tables =
    [
        "CREATE TABLE a(id INTEGER PRIMARY KEY, x, y INTEGER, s TEXT COLLATE NOCASE)",
        "CREATE TABLE b(id INTEGER PRIMARY KEY, x, y INTEGER, s TEXT)",
        "CREATE TABLE c(id, x, y)",
        "CREATE TABLE none(id INTEGER PRIMARY KEY, x)",
        "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40) INSERT INTO a SELECT i, i % 7, i % 5, 's' || (i % 4) FROM n",
        "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40) INSERT INTO b SELECT i, i % 9, i % 6, 'S' || (i % 3) FROM n",
        "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40) INSERT INTO c SELECT i * 1.0, CASE i % 5 WHEN 0 THEN NULL WHEN 1 THEN '3' ELSE i % 5 END, i % 6 FROM n",
    ];

    private static void Same(params string[] queries)
        => SqliteScriptDifferential.AssertSameTranscript([.. Tables, .. queries, "CREATE INDEX bx ON b(x, y)", "ANALYZE", .. queries]);

    [Fact]
    public void RangesOfTheInnerRowid_ReturnTheSameRows()
        => Same(
            "SELECT count(*), sum(b.y) FROM a JOIN b ON b.id < 9",
            "SELECT count(*), sum(b.y) FROM a JOIN b ON b.id > a.id - 2 AND b.id <= a.id",
            "SELECT a.id, b.id FROM a JOIN b ON b.id BETWEEN a.id AND a.x ORDER BY 1, 2",
            "SELECT a.id, b.id FROM a LEFT JOIN b ON b.id < a.x AND b.id > a.y ORDER BY 1, 2",
            "SELECT count(*) FROM a JOIN b ON b.id > 2.5 AND b.id < '7'",
            "SELECT count(*) FROM a JOIN b ON b.id < 'x'",
            "SELECT count(*) FROM a JOIN b ON b.id > 'x'",
            "SELECT count(*) FROM a JOIN b ON b.id > NULL",
            "SELECT count(*) FROM a JOIN b ON b.id >= x'31'",
            "SELECT count(*) FROM a JOIN b ON 5 > b.id AND 2 <= b.rowid");

    [Fact]
    public void ConditionsOnTheInnerTable_ReturnTheSameRows()
        => Same(
            "SELECT count(*), sum(b.y) FROM a JOIN b ON b.x IN (5, 6) AND a.x < b.y",
            "SELECT a.id, b.id FROM a LEFT JOIN b ON b.y BETWEEN 2 AND 3 AND b.x = 4 ORDER BY 1, 2",
            "SELECT count(*) FROM a JOIN c ON c.x IS NULL AND c.y > 2",
            "SELECT count(*) FROM a JOIN b ON b.s LIKE 's1%' AND a.y > 1",
            "SELECT count(*) FROM a JOIN b ON b.id = a.x AND b.y > 2",
            "SELECT a.id, b.id FROM a LEFT JOIN b ON b.id = a.x AND b.y > 2 ORDER BY 1",
            "SELECT a.y, count(*), sum(b.x) FROM a JOIN b ON b.id = a.x AND b.y > 2 GROUP BY a.y ORDER BY a.y",
            "SELECT sum(a.y) FROM a JOIN b ON a.x = b.id AND b.y = 3 WHERE a.id > 4");

    [Fact]
    public void ConditionsInWhere_JoinLikeConditionsInOn()
        => Same(
            "SELECT count(*), sum(b.y) FROM a, b WHERE a.x = b.x",
            "SELECT a.id, b.id FROM a, b WHERE b.id = a.x AND b.y > 1 ORDER BY 1",
            "SELECT a.id, c.y FROM a, b, c WHERE a.x = b.x AND c.x = b.y AND a.y = 2 ORDER BY 1, 2",
            "SELECT count(*) FROM a LEFT JOIN b ON b.id = a.id + 30, c WHERE c.y = a.y AND b.id IS NULL",
            "SELECT count(*) FROM a JOIN b LEFT JOIN c ON c.id = b.id WHERE b.x = a.x AND c.y = 2",
            "SELECT count(*) FROM a JOIN b RIGHT JOIN c ON c.id = b.id WHERE b.x = a.x",
            "SELECT count(*) FROM a, b WHERE a.s = b.s",
            "SELECT count(*) FROM a, b WHERE b.s = a.s AND b.id < 20",
            "SELECT count(*) FROM a, none WHERE a.x = none.x");

    [Fact]
    public void AggregatesOverJoins_FilterTheFirstTableEarly()
        => Same(
            "SELECT count(*) FROM c p JOIN c q ON q.id = p.id WHERE p.y = 5",
            "SELECT count(*) FROM c p JOIN c q ON q.x = p.y JOIN c r ON r.id = q.id",
            "SELECT count(*), max(q.x) FROM c p LEFT JOIN c q ON q.x = p.x WHERE p.y = 2 AND q.y IS NULL",
            "SELECT count(*) FROM a WHERE (SELECT count(*) FROM c p JOIN c q ON q.id = p.id WHERE p.y = a.y) > 3",
            "SELECT count(*) FROM a WHERE EXISTS (SELECT 1 FROM c p, c q WHERE q.x = p.x AND p.y = a.y AND q.y = 3)",
            "WITH k AS MATERIALIZED (SELECT x, y FROM c) SELECT count(*) FROM k JOIN a ON a.x = k.x JOIN b ON b.y = k.y");

    [Theory]
    [InlineData("SELECT count(*) FROM a JOIN b ON b.id < 9", "Gt", "Ge")]
    [InlineData("SELECT count(*) FROM a JOIN b ON b.id > a.id", "SeekGT")]
    [InlineData("SELECT count(*) FROM c p, c q WHERE q.x = p.y", "ProbeHashTable")]
    [InlineData("SELECT p.id FROM c p JOIN c q ON q.y BETWEEN 2 AND 3", "ProbeHashTable")]
    [InlineData("SELECT count(*) FROM a, b WHERE b.id = a.x AND b.y > 2", "NotExists")]
    public void InnerTables_AreNotReadInFullForEveryOuterRow(string query, params string[] anyOf)
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        foreach (string statement in Tables)
            DbHelper.Exec(connection, statement);
        List<string[]> program = DbHelper.Query(connection, "EXPLAIN " + query);
        Assert.Contains(program, row => anyOf.Contains(row[1]));
    }
}
