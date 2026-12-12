using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WindowFrameDifferentialTests
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE w(id INTEGER PRIMARY KEY, g, a, b, v)",
        "INSERT INTO w VALUES(1,1,1,1,10),(2,1,1,2,20),(3,1,1,2,30),(4,1,2,1,40),(5,2,1,1,50)," +
        "(6,2,1,1,60),(7,2,3,NULL,70),(8,2,3,NULL,80),(9,1,NULL,1,90),(10,1,NULL,1,100)",
    ];

    [Theory]
    [InlineData("SELECT id, sum(v) OVER (ORDER BY a, b) FROM w ORDER BY id")]
    [InlineData("SELECT id, count(*) OVER (ORDER BY a, b), rank() OVER (ORDER BY a, b) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY a, b) FROM w ORDER BY id")]
    [InlineData("SELECT id, count(v) OVER (PARTITION BY g ORDER BY a) FROM w ORDER BY id")]
    [InlineData("SELECT id, total(v) OVER (PARTITION BY g ORDER BY a, b RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, min(v) OVER (PARTITION BY g ORDER BY b), max(v) OVER (ORDER BY a DESC, b) FROM w ORDER BY id")]
    [InlineData("SELECT id, avg(v) OVER (PARTITION BY g ORDER BY a, b) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN CURRENT ROW AND 1 FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, count(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, max(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 1 FOLLOWING AND 2 FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, lag(v) OVER (PARTITION BY a ORDER BY id), lead(v, 2, -1) OVER (PARTITION BY g ORDER BY id) FROM w ORDER BY id")]
    [InlineData("SELECT id, lag(b, 1, 'none') OVER (ORDER BY id), lead(b) OVER (ORDER BY id) FROM w ORDER BY id")]
    [InlineData("SELECT id, first_value(v) OVER (PARTITION BY g ORDER BY b, id), last_value(v) OVER (PARTITION BY g ORDER BY b, id), last_value(v) OVER (PARTITION BY g ORDER BY b RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) IS NOT NULL FROM w ORDER BY id")]
    [InlineData("SELECT id, nth_value(v, 2) OVER (PARTITION BY g ORDER BY b, id) FROM w ORDER BY id")]
    [InlineData("SELECT id, first_value(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING), last_value(v) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM w ORDER BY id")]
    [InlineData("SELECT id, nth_value(v, 3) OVER (PARTITION BY g ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM w ORDER BY id")]
    public void SingleWindowFrames_MatchSqlite(string sql) => AssertSame(sql);

    [Theory]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g), sum(v) OVER (ORDER BY id) FROM w ORDER BY id")]
    [InlineData("SELECT id, row_number() OVER (ORDER BY v DESC), sum(v) OVER (PARTITION BY g ORDER BY id ROWS 1 PRECEDING) FROM w ORDER BY id")]
    [InlineData("SELECT id, lag(v) OVER (PARTITION BY a ORDER BY id), lead(v) OVER (ORDER BY id DESC), first_value(v) OVER (PARTITION BY g ORDER BY b, id) FROM w ORDER BY id")]
    [InlineData("SELECT id, rank() OVER (ORDER BY a), dense_rank() OVER (ORDER BY b), ntile(3) OVER (ORDER BY id), percent_rank() OVER (PARTITION BY g ORDER BY id), cume_dist() OVER (ORDER BY a) FROM w ORDER BY id")]
    [InlineData("SELECT g, sum(v) OVER w1, avg(v) OVER w2 FROM w WINDOW w1 AS (ORDER BY id), w2 AS (PARTITION BY g) ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING), max(v) OVER (PARTITION BY g) FROM w ORDER BY v DESC")]
    [InlineData("SELECT id, row_number() OVER (ORDER BY v DESC) rn, rank() OVER (PARTITION BY g ORDER BY a) rk FROM w ORDER BY rk, rn")]
    [InlineData("SELECT *, row_number() OVER (ORDER BY id DESC), count(*) OVER (PARTITION BY a) FROM w ORDER BY id")]
    [InlineData("SELECT DISTINCT g, count(*) OVER (PARTITION BY g), sum(v) OVER () FROM w ORDER BY g")]
    [InlineData("WITH c AS (SELECT * FROM w WHERE v > 20) SELECT id, sum(v) OVER (PARTITION BY g), max(v) OVER (ORDER BY id ROWS 1 PRECEDING) FROM c ORDER BY id LIMIT 3 OFFSET 1")]
    [InlineData("SELECT id, sum(v) OVER w1, avg(v) OVER w2, lag(v) OVER w1 FROM w WINDOW w1 AS (PARTITION BY g ORDER BY id), w2 AS (ORDER BY v DESC) ORDER BY id")]
    [InlineData("SELECT w.id, x.y, sum(w.v) OVER (PARTITION BY x.y), rank() OVER (ORDER BY w.v) FROM w JOIN (SELECT 1 AS y UNION ALL SELECT 2) x ON x.y = w.g ORDER BY w.id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g) * 2 + count(*) OVER (ORDER BY id) AS z FROM w ORDER BY z DESC, id")]
    [InlineData("SELECT id FROM w ORDER BY sum(v) OVER (PARTITION BY g), row_number() OVER (ORDER BY id DESC)")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id), count(*) OVER (PARTITION BY a ORDER BY id) FROM w WHERE v <> 50 ORDER BY id")]
    public void SeveralWindowSpecs_MatchSqlite(string sql) => AssertSame(sql);

    [Theory]
    [InlineData("SELECT DISTINCT g, count(*) OVER (PARTITION BY g) FROM w ORDER BY g")]
    [InlineData("SELECT id, a + sum(v) OVER (PARTITION BY g) FROM w ORDER BY id")]
    [InlineData("SELECT id FROM w ORDER BY sum(v) OVER (PARTITION BY g), id DESC")]
    [InlineData("SELECT id, 5 FROM w ORDER BY row_number() OVER (ORDER BY id DESC)")]
    [InlineData("SELECT c0, w0, sum(c3) OVER (ORDER BY c0) AS w1 FROM (SELECT id AS c0, g AS c1, v AS c3, sum(v) OVER (PARTITION BY g) AS w0 FROM w) ORDER BY c0")]
    [InlineData("SELECT * FROM (SELECT id, sum(v) OVER () s FROM w) WHERE id > 8 ORDER BY id")]
    public void WindowsOutsidePlainResultColumns_MatchSqlite(string sql) => AssertSame(sql);

    [Fact]
    public void StreamingWindowSums_UseCompensatedSummationAndReportOverflow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE n(id INTEGER PRIMARY KEY, x REAL NOT NULL)",
            "INSERT INTO n VALUES(1, 0.1), (2, 0.2), (3, 0.3), (4, 1e16), (5, 1.0), (6, -1e16)",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING) FROM n",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING) FROM n WHERE 1",
            "CREATE TABLE m(id INTEGER PRIMARY KEY, x INT)",
            "INSERT INTO m VALUES(1, 1), (2, 2.5), (3, '7'), (4, 'abc'), (5, NULL), (6, 0.1), (7, 0.2), (8, 0.3), (9, NULL), (10, NULL)",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING) FROM m",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING) FROM m WHERE 1",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS BETWEEN 0 PRECEDING AND 0 FOLLOWING) FROM m",
            "CREATE TABLE o(id INTEGER PRIMARY KEY, x INTEGER NOT NULL)",
            "INSERT INTO o VALUES(1, 9223372036854775807), (2, 1), (3, -5)",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING) FROM o",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 0 FOLLOWING) FROM o",
            "SELECT id, sum(x) OVER (ORDER BY id ROWS BETWEEN 0 PRECEDING AND 0 FOLLOWING) FROM o");
    }

    [Fact]
    public void StreamingWindowSums_RestartWhenAStatementRunsAgain()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE n(id INTEGER PRIMARY KEY, x REAL NOT NULL)");
        DbHelper.Exec(connection, "INSERT INTO n VALUES(1, 0.5), (2, 1.5), (3, 2.0)");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(s, ',') FROM (SELECT sum(x) OVER (ORDER BY id ROWS UNBOUNDED PRECEDING) AS s, " +
                              "sum(x) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 0 FOLLOWING) AS m FROM n)";
        var results = new List<string?>();
        for (int i = 0; i < 3; i++)
            results.Add(command.ExecuteScalar()?.ToString());

        Assert.Equal(["0.5,2.0,4.0", "0.5,2.0,4.0", "0.5,2.0,4.0"], results);
    }

    [Fact]
    public void SubqueriesThatSort_CanRunAgainOnTheSameCommand()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE n(id INTEGER PRIMARY KEY, x REAL NOT NULL)");
        DbHelper.Exec(connection, "INSERT INTO n VALUES(1, 0.5), (2, 1.5), (3, 2.0)");
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT group_concat(x, ',') FROM (SELECT DISTINCT x FROM n ORDER BY x DESC LIMIT 5)";
        var results = new List<string?>();
        for (int i = 0; i < 3; i++)
            results.Add(command.ExecuteScalar()?.ToString());

        Assert.Equal(["2.0,1.5,0.5", "2.0,1.5,0.5", "2.0,1.5,0.5"], results);
    }

    private static void AssertSame(string sql)
    {
        var statements = new List<string>(Setup) { sql };
        SqliteScriptDifferential.AssertSameTranscript(statements.ToArray());
    }
}
