using Xunit;

namespace SatsaviDB.Tests;

public sealed class BareColumnAggregateDifferentialTests
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE m(id INTEGER PRIMARY KEY, k TEXT, v INT, w TEXT)",
        "INSERT INTO m(k, v, w) VALUES ('a', 1, 'one'), ('a', 5, 'five'), ('a', 3, 'three'), ('b', 2, 'two'), " +
        "('b', 0, 'zero'), ('b', 2, 'two2'), ('b', NULL, 'nul'), ('c', NULL, 'cn1'), ('c', NULL, 'cn2')",
        "CREATE TABLE d(k TEXT, label TEXT)",
        "INSERT INTO d VALUES ('a', 'A'), ('b', 'B'), ('c', 'C')",
        "CREATE TABLE c(k TEXT COLLATE NOCASE, v INT)",
        "INSERT INTO c VALUES ('a', 1), ('A', 5), ('a', 3), ('B', 1), ('b', 2)",
    ];

    [Theory]
    [InlineData("SELECT k, max(v), w FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, min(v), w FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, w, count(*) FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, max(v), min(v), w FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, min(v), max(v), w FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, max(v), min(v), max(v), w FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, max(v) + 1, w || '!' FROM m GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, w FROM m GROUP BY k HAVING max(v) > 0 ORDER BY k")]
    [InlineData("SELECT k, max(v), w FROM m WHERE v IS NOT NULL AND w <> 'two2' GROUP BY k ORDER BY k")]
    [InlineData("SELECT k, max(v), w FROM m GROUP BY k HAVING count(*) > 1 ORDER BY 2")]
    [InlineData("SELECT k, max(v), upper(w), id FROM m GROUP BY k ORDER BY 1")]
    [InlineData("SELECT k, w, max(id), min(v) FROM m GROUP BY k ORDER BY 1")]
    [InlineData("SELECT m.k, max(v), w, label FROM m JOIN d ON d.k = m.k GROUP BY m.k ORDER BY 1")]
    [InlineData("SELECT * FROM (SELECT k, max(v) AS mv, w FROM m GROUP BY k) ORDER BY 1")]
    [InlineData("SELECT max(v), w, k FROM m")]
    [InlineData("SELECT min(v), w, k FROM m")]
    [InlineData("SELECT w, k, count(*) FROM m")]
    [InlineData("SELECT min(w), id FROM m")]
    [InlineData("SELECT max(v), w, label FROM m JOIN d ON d.k = m.k")]
    [InlineData("SELECT k, max(v) FROM c GROUP BY k ORDER BY 1")]
    [InlineData("SELECT k, min(v) FROM c GROUP BY k ORDER BY 1")]
    [InlineData("SELECT k, count(*) FROM c GROUP BY k ORDER BY 1")]
    public void BareColumnsComeFromTheMinMaxRowOrTheFirstRow(string sql)
    {
        using var pair = new SqliteDifferentialPair();
        pair.Exec(Setup);
        pair.AssertSameRows(sql);
        pair.Exec("CREATE INDEX mk ON m(k)");
        pair.AssertSameRows(sql);
    }
}
