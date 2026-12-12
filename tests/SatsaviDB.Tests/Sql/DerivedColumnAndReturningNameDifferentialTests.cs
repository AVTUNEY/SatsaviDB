using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class DerivedColumnAndReturningNameDifferentialTests
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE a(id INTEGER PRIMARY KEY, b)",
        "CREATE TABLE c(id INTEGER PRIMARY KEY, b)",
        "INSERT INTO a VALUES(1, 'a1'), (2, 'a2')",
        "INSERT INTO c VALUES(1, 'c1'), (2, 'c2')",
        "CREATE VIEW v AS SELECT a.b, c.b FROM a JOIN c ON a.id = c.id",
        "CREATE TABLE t(g, x, b)",
        "INSERT INTO t VALUES(1, 5, 'a'), (1, 9, 'b'), (1, 2, 'c'), (2, 7, 'd'), (2, 3, 'e'), (2, 1, 'f')",
    ];

    [Theory]
    [InlineData("SELECT * FROM (SELECT a.b, c.b FROM a JOIN c ON a.id = c.id) ORDER BY 1")]
    [InlineData("SELECT * FROM (SELECT a.id, a.b, c.id, c.b FROM a JOIN c ON a.id = c.id) ORDER BY 1")]
    [InlineData("SELECT \"b:1\" FROM (SELECT a.b, c.b FROM a JOIN c ON a.id = c.id) ORDER BY 1")]
    [InlineData("WITH x AS (SELECT a.b, c.b FROM a JOIN c ON a.id = c.id) SELECT * FROM x ORDER BY 1")]
    [InlineData("SELECT * FROM v ORDER BY 1")]
    [InlineData("SELECT * FROM (SELECT 1 AS x, 2 AS x, 3 AS x)")]
    [InlineData("SELECT * FROM (SELECT 1 AS x, 2 AS \"x:1\", 3 AS x)")]
    [InlineData("SELECT * FROM (SELECT a.*, c.* FROM a JOIN c ON a.id = c.id) ORDER BY 1")]
    [InlineData("WITH y(p, p) AS (SELECT 1, 2) SELECT * FROM y")]
    [InlineData("SELECT * FROM (SELECT a.b, c.b, a.b FROM a JOIN c ON a.id = c.id) WHERE \"b:2\" = 'a1'")]
    [InlineData("SELECT g, b FROM t GROUP BY g ORDER BY max(x)")]
    [InlineData("SELECT g, b FROM t GROUP BY g ORDER BY min(x)")]
    [InlineData("SELECT g, b FROM t GROUP BY g ORDER BY max(x) DESC")]
    [InlineData("SELECT g, b FROM t GROUP BY g ORDER BY count(*), max(x)")]
    [InlineData("SELECT g, b, min(x) FROM t GROUP BY g ORDER BY max(x)")]
    [InlineData("SELECT g, b FROM t GROUP BY g HAVING max(x) > 0 ORDER BY g")]
    [InlineData("SELECT b FROM t ORDER BY max(x)")]
    public void NamesAndRows_MatchSqlite(string sql) => AssertSameNamesAndRows(Setup, sql);

    [Theory]
    [InlineData("INSERT INTO a VALUES(3, 'a3') RETURNING id, b, b || 'x', *, rowid, upper(b) AS u")]
    [InlineData("UPDATE a SET b = 'q' WHERE id = 1 RETURNING *, b, id + 1, oid")]
    [InlineData("DELETE FROM a WHERE id = 2 RETURNING a.b, *, _rowid_ * 2")]
    [InlineData("INSERT INTO t VALUES(3, 4, 'z') RETURNING *, rowid, x * 2 AS dbl")]
    [InlineData("UPDATE c SET b = b || '!' RETURNING length(b), \"b\"")]
    [InlineData("UPDATE c SET b = 'x' RETURNING c.*")]
    public void ReturningNamesAndRows_MatchSqlite(string sql) => AssertSameNamesAndRows(Setup, sql);

    private static void AssertSameNamesAndRows(string[] setup, string sql)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(setup);
        Assert.Equal(Describe(() => SqliteResult(harness.Sqlite, sql)), Describe(() => SatsaviResult(harness.Satsavi, sql)));
    }

    private static string Describe(System.Func<(List<string> Names, List<string[]> Rows)> run)
    {
        try
        {
            var (names, rows) = run();
            var parts = new List<string> { string.Join(",", names) };
            foreach (string[] row in rows)
                parts.Add(string.Join("|", row));
            return string.Join(" / ", parts);
        }
        catch (SqliteException exception)
        {
            return "error: " + exception.Message.Replace("SQLite Error 1: '", "").TrimEnd('.', '\'');
        }
        catch (SatsaviException exception)
        {
            return "error: " + exception.Message;
        }
    }

    private static (List<string>, List<string[]>) SqliteResult(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
            names.Add(reader.GetName(i));
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? "null" : System.Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
            rows.Add(row);
        }

        return (names, rows);
    }

    private static (List<string>, List<string[]>) SatsaviResult(SatsaviConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
            names.Add(reader.GetName(i));
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                row[i] = reader.IsDBNull(i) ? "null" : System.Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!;
            rows.Add(row);
        }

        return (names, rows);
    }
}
