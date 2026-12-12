using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ResultColumnNameDifferentialTests
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE t(id INTEGER PRIMARY KEY, a TEXT, b INT, \"Mixed Col\" INT)",
        "CREATE TABLE r(a, b)",
        "INSERT INTO t VALUES (1, 'x', 2, 3)",
        "INSERT INTO r VALUES (1, 2)",
        "CREATE VIEW v AS SELECT a+1, upper(a), b AS named FROM t",
    ];

    [Theory]
    [InlineData("SELECT -id, a||b, id+b, count(*), CAST(b AS TEXT), CASE WHEN b>1 THEN 'p' END FROM t")]
    [InlineData("SELECT \"a\", [b], `id`, t.a, (a), ((b)), \"Mixed Col\", a AS alias FROM t")]
    [InlineData("SELECT abs( id ), 1+1, 'lit', NULL, x'00', 1.5, 1e3, 0x10, true FROM t")]
    [InlineData("SELECT rowid, t.rowid, _rowid_, oid FROM t")]
    [InlineData("SELECT rowid, oid, _rowid_, a FROM r")]
    [InlineData("SELECT (SELECT 1), EXISTS (SELECT 1), b IN (1,2), a LIKE 'x', +b, ~b, NOT b FROM t")]
    [InlineData("SELECT b IS NULL, b NOTNULL, b BETWEEN 1 AND 3, a COLLATE NOCASE, current_date IS NOT NULL FROM t")]
    [InlineData("SELECT COUNT(*), Max(b), A, T.A, ID FROM t")]
    [InlineData("SELECT a /* note */ || b FROM t")]
    [InlineData("SELECT id+1 FROM t UNION SELECT b+2 FROM t")]
    [InlineData("SELECT * FROM (SELECT a+1, b*2 FROM r)")]
    [InlineData("SELECT q.* FROM (SELECT a||'s' FROM r) AS q")]
    [InlineData("SELECT * FROM v")]
    [InlineData("WITH c AS (SELECT id*3 FROM t) SELECT * FROM c")]
    [InlineData("SELECT *, id*2 FROM t")]
    [InlineData("SELECT id*2, * FROM t")]
    [InlineData("SELECT DISTINCT a||'z' FROM t")]
    [InlineData("SELECT a||'z' FROM t ORDER BY 1")]
    [InlineData("SELECT a, sum(b)*2 FROM r GROUP BY a HAVING sum(b) > 0 ORDER BY 1 LIMIT 5")]
    [InlineData("SELECT group_concat(DISTINCT a), min(b) FROM t")]
    public void NamesMatchSqliteIgnoringCase(string sql)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Setup);

        using SqliteCommand command = harness.Sqlite.CreateCommand();
        command.CommandText = sql;
        var expected = new List<string>();
        using (SqliteDataReader reader = command.ExecuteReader())
        {
            for (int i = 0; i < reader.FieldCount; i++)
                expected.Add(reader.GetName(i));
        }

        using SatsaviCommand satsavi = harness.Satsavi.CreateCommand(sql);
        var actual = new List<string>();
        using (SatsaviDataReader reader = satsavi.ExecuteReader())
        {
            for (int i = 0; i < reader.FieldCount; i++)
                actual.Add(reader.GetName(i));
        }

        Assert.Equal(string.Join(" | ", expected), string.Join(" | ", actual), ignoreCase: true);
    }
}
