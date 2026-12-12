using Xunit;

namespace SatsaviDB.Tests;

public sealed class RenameColumnDifferentialTests
{
    private static void SameAfterRename(string definition, params string[] queries)
        => SqliteScriptDifferential.AssertSameTranscript(
        [
            "CREATE TABLE t(a INTEGER, b)",
            "CREATE TABLE u(a, c)",
            "INSERT INTO t VALUES (1, 2), (3, 4)",
            "INSERT INTO u VALUES (1, 2), (5, 6)",
            "CREATE UNIQUE INDEX ta ON t(a)",
            definition,
            "ALTER TABLE t RENAME COLUMN a TO z",
            .. queries,
        ]);

    [Theory]
    [InlineData("SELECT x.a AS q FROM t x WHERE x.a IN (SELECT a FROM t)")]
    [InlineData("SELECT u.a, t.a AS q, 'a' FROM t JOIN u ON u.a = t.a")]
    [InlineData("SELECT a FROM u WHERE c IN (SELECT b FROM t WHERE a = 1)")]
    [InlineData("SELECT d.a FROM (SELECT b AS a FROM t) d")]
    [InlineData("WITH c(a) AS (SELECT b FROM t) SELECT a FROM c")]
    [InlineData("SELECT a FROM t UNION SELECT c FROM u ORDER BY a")]
    [InlineData("SELECT b AS a FROM t WHERE a = 1 ORDER BY a")]
    [InlineData("SELECT b FROM t WHERE EXISTS (SELECT 1 FROM u WHERE a = 1 AND t.a < c)")]
    [InlineData("SELECT sum(a) OVER (PARTITION BY a ORDER BY a) AS s, CASE a WHEN 1 THEN a END AS k FROM main.t")]
    public void Views_KeepTheirMeaning(string query)
        => SameAfterRename("CREATE VIEW v AS " + query, "SELECT * FROM v ORDER BY 1");

    [Theory]
    [InlineData("AFTER INSERT ON t BEGIN UPDATE u SET a = new.a WHERE c = (SELECT max(b) FROM t WHERE a = 1); END")]
    [InlineData("AFTER UPDATE OF b, a ON t WHEN old.a > 0 BEGIN INSERT INTO u(a) SELECT a FROM t; DELETE FROM u WHERE a = old.a; END")]
    [InlineData("AFTER INSERT ON u BEGIN INSERT INTO t(a, b) VALUES (new.a, 1); UPDATE t SET b = 2, a = new.a + 10 WHERE a = new.a; END")]
    [InlineData("AFTER INSERT ON u BEGIN INSERT INTO t(a, b) VALUES (1, 2) ON CONFLICT(a) DO UPDATE SET a = excluded.a + 50, b = a + 1 WHERE a > 0; END")]
    public void Triggers_KeepTheirMeaning(string trigger)
        => SameAfterRename(
            "CREATE TRIGGER g " + trigger,
            "INSERT INTO t VALUES (7, 8)",
            "UPDATE t SET z = z + 20 WHERE z = 3",
            "INSERT INTO u VALUES (9, 9)",
            "SELECT * FROM t ORDER BY 1",
            "SELECT * FROM u ORDER BY 1, 2");

    [Fact]
    public void DeclaredTypes_KeepTheirArguments()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a varchar(10), b DECIMAL( 5 , 2 ) NOT NULL, c CHARACTER VARYING(3), d INTEGER(4) PRIMARY KEY, e)",
            "INSERT INTO t VALUES (12, '3.50', 4, 'x', 1)",
            "SELECT name, type FROM pragma_table_info('t')",
            "SELECT typeof(a), typeof(b), typeof(c), typeof(d), rowid FROM t",
            "ALTER TABLE t RENAME COLUMN a TO z",
            "SELECT name, type FROM pragma_table_info('t')");
}
