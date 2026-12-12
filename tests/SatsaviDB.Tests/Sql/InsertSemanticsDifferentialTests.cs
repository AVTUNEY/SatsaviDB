using Xunit;

namespace SatsaviDB.Tests;

public sealed class InsertSemanticsDifferentialTests
{
    [Fact]
    public void InsertIntoMissingTableOrView_Fails()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "INSERT INTO nosuch VALUES(1)",
            "INSERT INTO main.nosuch VALUES(1)",
            "CREATE TABLE t(a, b)",
            "CREATE VIEW v AS SELECT a FROM t",
            "INSERT INTO v VALUES(1)",
            "SELECT count(*) FROM t");
    }

    [Fact]
    public void WrongNumberOfValues_Fails()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a, b)",
            "INSERT INTO t VALUES(1)",
            "INSERT INTO t VALUES(1, 2, 3)",
            "INSERT INTO t(a, b) VALUES(1)",
            "INSERT INTO t(a) VALUES(1, 2)",
            "INSERT INTO t VALUES(1, 2), (3)",
            "INSERT INTO t SELECT 1",
            "INSERT INTO t(a) SELECT 1, 2",
            "INSERT INTO t(nosuch) VALUES(1)",
            "INSERT INTO t(a, b) VALUES(1, 2)",
            "SELECT * FROM t");
    }

    [Fact]
    public void NullIntoIntegerPrimaryKey_AllocatesRowids()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO p VALUES(NULL, 'a')",
            "INSERT INTO p VALUES(NULL, 'b')",
            "INSERT INTO p VALUES(NULL, 'c'), (NULL, 'd'), (10, 'e'), (NULL, 'f')",
            "INSERT INTO p(v) VALUES('g'), ('h')",
            "INSERT INTO p SELECT NULL, 'i' UNION ALL SELECT NULL, 'j'",
            "SELECT id, typeof(id), v FROM p ORDER BY id");
    }

    [Fact]
    public void MultiRowInsertIntoAutoincrementTable_AdvancesRowids()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE a(id INTEGER PRIMARY KEY AUTOINCREMENT, v)",
            "INSERT INTO a(v) VALUES('x'), ('y'), ('z')",
            "INSERT INTO a VALUES(NULL, 'w'), (NULL, 'q')",
            "SELECT * FROM a ORDER BY id");
    }

    [Fact]
    public void IntegerPrimaryKey_RejectsValuesThatAreNotIntegers()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO p VALUES('abc', 'a')",
            "INSERT INTO p VALUES(9.5, 'a')",
            "INSERT INTO p VALUES(x'01', 'a')",
            "INSERT INTO p VALUES('7', 'a')",
            "INSERT INTO p VALUES(8.0, 'a')",
            "INSERT INTO p SELECT 'abc', 'b'",
            "SELECT id, typeof(id), v FROM p ORDER BY id");
    }

    [Fact]
    public void InsertSelect_EnforcesConstraints()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, v UNIQUE, w NOT NULL, CHECK (w <> 'bad'))",
            "INSERT INTO p VALUES(1, 'a', 'x')",
            "INSERT INTO p SELECT 1, 'b', 'x'",
            "INSERT INTO p SELECT 2, 'a', 'x'",
            "INSERT INTO p SELECT 3, 'c', NULL",
            "INSERT INTO p SELECT 4, 'd', 'bad'",
            "INSERT INTO p SELECT 5, 'e', 'x' UNION ALL SELECT 6, 'e', 'x'",
            "INSERT OR IGNORE INTO p SELECT 7, 'a', 'x' UNION ALL SELECT 8, 'h', 'x'",
            "SELECT * FROM p ORDER BY id");
    }

    [Fact]
    public void InsertSelect_RunsTheFullSelect()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE s(g, x)",
            "INSERT INTO s VALUES(1, 10), (1, 20), (2, 30), (2, 30), (3, NULL)",
            "CREATE TABLE d(a, b)",
            "INSERT INTO d SELECT g, sum(x) FROM s GROUP BY g",
            "INSERT INTO d SELECT DISTINCT g, x FROM s WHERE g = 2",
            "INSERT INTO d SELECT g, x FROM s ORDER BY x DESC LIMIT 2 OFFSET 1",
            "INSERT INTO d SELECT * FROM (SELECT g * 100, count(*) FROM s GROUP BY g) WHERE 1",
            "INSERT INTO d SELECT count(*), max(x) FROM s",
            "INSERT INTO d WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 3) SELECT n, -n FROM c",
            "WITH w AS (SELECT g FROM s WHERE x IS NULL) INSERT INTO d SELECT g, 'cte' FROM w",
            "INSERT INTO d SELECT a, b FROM d WHERE a = 1",
            "INSERT INTO d(b) SELECT x FROM s WHERE g = 1",
            "SELECT rowid, a, b FROM d ORDER BY rowid");
    }

    [Fact]
    public void InsertSelectWithParameters_BindsEveryParameter()
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth("CREATE TABLE s(x)", "INSERT INTO s VALUES(1), (2), (3)", "CREATE TABLE d(a, b)");
        const string sql =
            "WITH c AS (SELECT x FROM s WHERE x >= @low) INSERT INTO d SELECT x, @tag FROM c WHERE x <= @high";
        using (var command = harness.Sqlite.CreateCommand())
        {
            command.CommandText = sql;
            command.Parameters.AddWithValue("@low", 2L);
            command.Parameters.AddWithValue("@tag", "t");
            command.Parameters.AddWithValue("@high", 3L);
            command.ExecuteNonQuery();
        }
        using (var command = harness.Satsavi.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("@low", 2L);
            command.Parameters.AddWithValue("@tag", "t");
            command.Parameters.AddWithValue("@high", 3L);
            command.ExecuteNonQuery();
        }
        harness.AssertSameRows("SELECT a, b FROM d ORDER BY a");
    }

    [Fact]
    public void ExplicitRowidColumn_IsStored()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE r(x, y)",
            "INSERT INTO r(rowid, x) VALUES(10, 'a')",
            "INSERT INTO r(rowid, x) VALUES(10, 'b')",
            "INSERT INTO r(oid, x) VALUES(NULL, 'c')",
            "INSERT INTO r(_rowid_, x) VALUES('abc', 'd')",
            "CREATE TABLE k(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO k(rowid, v) VALUES(5, 'k')",
            "SELECT rowid, x, y FROM r ORDER BY rowid",
            "SELECT id, rowid, v FROM k");
    }

    [Fact]
    public void TextPrimaryKey_DoesNotOverwriteOtherRows()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE s(name TEXT PRIMARY KEY, v)",
            "INSERT INTO s VALUES('k1', 1)",
            "INSERT INTO s VALUES('k2', 2), ('k3', 3)",
            "INSERT INTO s SELECT 'k4', 4",
            "SELECT rowid, name, v FROM s ORDER BY rowid");
    }

    [Fact]
    public void ConflictClauses_FollowSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE w(a INTEGER PRIMARY KEY, b UNIQUE, c NOT NULL DEFAULT 'dflt')",
            "CREATE INDEX w_c ON w(c)",
            "INSERT INTO w VALUES(1, 'a', 'x'), (2, 'b', 'y'), (3, 'q', 'z')",
            "INSERT OR REPLACE INTO w VALUES(5, 'q', 'r')",
            "INSERT OR REPLACE INTO w VALUES(1, 'b', 's')",
            "INSERT OR REPLACE INTO w VALUES(6, 'n', NULL)",
            "SELECT * FROM w ORDER BY a",
            "SELECT c FROM w WHERE c >= '' ORDER BY c",
            "INSERT OR IGNORE INTO w VALUES(7, 'b', 'i'), (8, 'h', NULL), (9, 'i', 'i')",
            "INSERT OR FAIL INTO w VALUES(10, 'r', 'f'), (11, 'q', 'f'), (12, 's', 'f')",
            "SELECT * FROM w ORDER BY a",
            "BEGIN",
            "INSERT INTO w VALUES(20, 'u', 'u')",
            "INSERT OR ROLLBACK INTO w VALUES(21, 'v', 'v'), (22, 'u', 'u')",
            "COMMIT",
            "BEGIN",
            "INSERT INTO w VALUES(30, 'u2', 'u')",
            "INSERT OR FAIL INTO w VALUES(31, 'v2', 'v'), (32, 'u2', 'u')",
            "COMMIT",
            "SELECT * FROM w ORDER BY a",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void UpsertOnUniqueIndexTarget_UpdatesTheConflictingRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE u(id INTEGER PRIMARY KEY, k UNIQUE, n)",
            "INSERT INTO u VALUES(1, 'a', 1)",
            "INSERT INTO u VALUES(2, 'a', 5) ON CONFLICT(k) DO UPDATE SET n = n + excluded.n",
            "INSERT INTO u VALUES(3, 'b', 7) ON CONFLICT(k) DO UPDATE SET n = n + excluded.n",
            "INSERT INTO u VALUES(4, 'a', 1) ON CONFLICT DO NOTHING",
            "INSERT INTO u VALUES(1, 'z', 1) ON CONFLICT(k) DO NOTHING",
            "SELECT * FROM u ORDER BY id",
            "SELECT k FROM u WHERE k >= '' ORDER BY k");
    }

    [Fact]
    public void FtsInsertWithExplicitRowid_KeepsTheRowid()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE VIRTUAL TABLE f USING fts5(body)",
            "INSERT INTO f(rowid, body) VALUES(42, 'hello world')",
            "INSERT INTO f(body) VALUES('second')",
            "SELECT rowid, body FROM f ORDER BY rowid",
            "SELECT rowid FROM f WHERE f MATCH 'hello'",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void ExplicitRowidBelowTheMaximum_DoesNotSteerLaterRowidsOntoExistingRows()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE q(v NOT NULL)",
            "INSERT INTO q VALUES('a'), ('b'), ('c')",
            "INSERT INTO q VALUES(NULL)",
            "INSERT INTO q(rowid, v) VALUES(-1, 'neg')",
            "INSERT INTO q(v) VALUES('n1')",
            "INSERT INTO q(v) VALUES('n2')",
            "INSERT INTO q(v) VALUES('n3')",
            "SELECT rowid, * FROM q ORDER BY rowid",
            "CREATE TABLE p(id INTEGER PRIMARY KEY, v NOT NULL)",
            "INSERT INTO p VALUES(1, 'a'), (2, 'b'), (3, 'c')",
            "INSERT INTO p VALUES(4, NULL)",
            "INSERT INTO p VALUES(-1, 'neg')",
            "INSERT INTO p(v) VALUES('n1'), ('n2')",
            "INSERT INTO p(v) VALUES('n3')",
            "SELECT * FROM p ORDER BY id");
    }

    [Fact]
    public void MaximumRowidWithoutAutoincrement_PicksAnUnusedPositiveRowid()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO p VALUES(9223372036854775807, 'max')",
            "INSERT INTO p(v) VALUES('a')",
            "INSERT INTO p(v) VALUES('b'), ('c')",
            "SELECT count(*), count(DISTINCT id), min(id) > 0 FROM p",
            "SELECT v FROM p ORDER BY v");
    }
}
