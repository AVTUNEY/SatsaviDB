using Xunit;

namespace SatsaviDB.Tests;

public sealed class SubqueryScopeDifferentialTests
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE u(id INTEGER PRIMARY KEY, v TEXT, w INT)",
        "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT, w INT)",
        "CREATE INDEX tw ON t(w)",
        "INSERT INTO u VALUES (1, 'x', 10), (2, 'y', 20), (3, 'z', 3)",
        "INSERT INTO t VALUES (1, 'z', 1), (2, 'q', 2), (5, 'x', 3)",
    ];

    [Theory]
    [InlineData("SELECT id FROM u WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.v = 'y') ORDER BY id")]
    [InlineData("SELECT id FROM u WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.w = 10) ORDER BY id")]
    [InlineData("SELECT id FROM u WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.id = 3) ORDER BY id")]
    [InlineData("SELECT id FROM u WHERE NOT EXISTS (SELECT 1 FROM t AS u WHERE u.w = 20) ORDER BY id")]
    [InlineData("SELECT id FROM u WHERE w IN (SELECT u.w FROM t AS u) ORDER BY id")]
    [InlineData("SELECT id, (SELECT u.v FROM t AS u WHERE u.id = 5) FROM u ORDER BY id")]
    [InlineData("SELECT id, (SELECT u.v FROM t AS u WHERE u.w = 3) FROM u ORDER BY id")]
    [InlineData("SELECT id, (SELECT count(*) FROM t AS u WHERE u.w = 10) FROM u ORDER BY id")]
    [InlineData("SELECT id, (SELECT sum(u.w) FROM t AS u WHERE u.id > 1) FROM u ORDER BY id")]
    [InlineData("SELECT x.id FROM u AS x WHERE EXISTS (SELECT 1 FROM t AS x WHERE x.w = 10) ORDER BY 1")]
    [InlineData("SELECT x.id FROM u AS x WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.v = x.v) ORDER BY 1")]
    [InlineData("SELECT u.id, (SELECT t.v FROM u AS t WHERE t.id = 3) FROM u ORDER BY 1")]
    [InlineData("SELECT id FROM u WHERE EXISTS (SELECT 1 FROM (SELECT * FROM t) AS u WHERE u.v = 'y')")]
    [InlineData("SELECT id FROM u WHERE EXISTS (WITH c AS (SELECT * FROM t) SELECT 1 FROM c AS u WHERE u.v = 'y')")]
    public void InnerAliasShadowsOuterTable(string sql)
    {
        using var pair = new SqliteDifferentialPair();
        pair.Exec(Setup);
        pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("UPDATE u SET v = (SELECT u.v FROM t AS u WHERE u.id = 5) WHERE id = 3")]
    [InlineData("UPDATE u SET v = (SELECT k.v FROM t AS k WHERE k.id = 2) WHERE id = 3")]
    [InlineData("UPDATE u SET v = 'n' WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.id = 5) AND id = 2")]
    [InlineData("UPDATE u SET v = 'o' WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.id = 5)")]
    [InlineData("UPDATE u SET v = (SELECT k.v FROM t k WHERE k.id = u.id)")]
    [InlineData("DELETE FROM u WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.id = 2) AND id = 3")]
    [InlineData("DELETE FROM u WHERE id = 2 AND EXISTS (SELECT 1 FROM t AS k WHERE k.w = 2)")]
    [InlineData("DELETE FROM u WHERE EXISTS (SELECT 1 FROM t AS k WHERE k.w = 2)")]
    [InlineData("DELETE FROM u WHERE id = (SELECT u.id FROM t AS u WHERE u.w = 1)")]
    [InlineData("INSERT INTO u(v) SELECT v FROM t AS u WHERE EXISTS (SELECT 1 FROM t AS k WHERE k.id = u.id)")]
    public void DmlSubqueriesKeepTheTargetCursor(string sql)
    {
        using var pair = new SqliteDifferentialPair();
        pair.Exec(Setup);
        pair.Exec(sql);
        pair.AssertSameRows("SELECT id, v, w FROM u ORDER BY id");
        pair.AssertIntegrityOk();
    }
}
