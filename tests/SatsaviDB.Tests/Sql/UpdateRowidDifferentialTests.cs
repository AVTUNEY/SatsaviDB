using System.IO;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class UpdateRowidDifferentialTests
{
    [Fact]
    public void UpdatingTheIntegerPrimaryKey_MovesTheRowAndItsIndexEntries()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT UNIQUE, w)",
            "CREATE INDEX tw ON t(w)",
            "INSERT INTO t VALUES(1, 'a', 10), (2, 'b', 20), (3, 'c', 30)",
            "UPDATE t SET id = 10 WHERE id = 1",
            "SELECT rowid, id, v, w FROM t ORDER BY rowid",
            "SELECT id FROM t WHERE id = 10",
            "SELECT id FROM t WHERE id = 1",
            "SELECT id FROM t WHERE w = 10",
            "SELECT id FROM t WHERE v = 'a'",
            "UPDATE t SET id = id * 100 WHERE w >= 20",
            "SELECT rowid, id, v, w FROM t ORDER BY rowid",
            "SELECT id, v FROM t WHERE v >= 'a' ORDER BY v",
            "UPDATE t SET id = -id",
            "SELECT rowid, id FROM t ORDER BY id",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void UpdatingRowidNames_MovesTheRowWithoutTouchingColumns()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE u(a TEXT, b UNIQUE)",
            "INSERT INTO u VALUES('x', 1), ('y', 2)",
            "UPDATE u SET rowid = 50 WHERE a = 'x'",
            "SELECT rowid, a, b FROM u ORDER BY rowid",
            "UPDATE u SET oid = oid + 10, b = b + 5",
            "SELECT rowid, a, b FROM u ORDER BY rowid",
            "SELECT a FROM u WHERE b = 7",
            "UPDATE u SET _rowid_ = 60 WHERE a = 'y'",
            "UPDATE u SET rowid = 60 WHERE a = 'x'",
            "SELECT rowid, a, b FROM u ORDER BY rowid",
            "UPDATE u SET nosuch = 1",
            "CREATE TABLE r(rowid TEXT, v)",
            "INSERT INTO r VALUES('k', 1)",
            "UPDATE r SET rowid = 'z'",
            "SELECT _rowid_, * FROM r");
    }

    [Fact]
    public void NewRowidMustBeAnInteger()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO t VALUES(1, 'a'), (2, 'b')",
            "UPDATE t SET id = NULL WHERE id = 1",
            "UPDATE t SET id = 'abc' WHERE id = 1",
            "UPDATE t SET id = 1.5 WHERE id = 1",
            "UPDATE t SET rowid = NULL WHERE id = 1",
            "UPDATE t SET id = '7' WHERE id = 1",
            "UPDATE t SET id = 8.0 WHERE id = 2",
            "SELECT rowid, id, typeof(id), v FROM t ORDER BY id");
    }

    [Fact]
    public void RowidConflicts_FollowTheConflictClause()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT UNIQUE, w)",
            "CREATE INDEX tw ON t(w) WHERE w > 15",
            "INSERT INTO t VALUES(1, 'a', 10), (2, 'b', 20), (3, 'c', 30), (4, 'd', 40)",
            "UPDATE t SET id = 2 WHERE id = 3",
            "UPDATE OR FAIL t SET id = 2 WHERE id = 3",
            "UPDATE OR ROLLBACK t SET id = 2 WHERE id = 3",
            "UPDATE t SET id = id + 1",
            "SELECT rowid, id, v, w FROM t ORDER BY id",
            "UPDATE OR IGNORE t SET id = id + 1",
            "SELECT rowid, id, v, w FROM t ORDER BY id",
            "UPDATE OR REPLACE t SET id = 2 WHERE id = 5",
            "SELECT rowid, id, v, w FROM t ORDER BY id",
            "SELECT id FROM t WHERE w > 15 ORDER BY w",
            "UPDATE OR REPLACE t SET id = 2",
            "SELECT rowid, id, v, w FROM t ORDER BY id",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void FailedRowidUpdate_LeavesEarlierRowsOfTheStatementUnchanged()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "INSERT INTO t VALUES(1, 'a'), (2, 'b'), (5, 'c')",
            "BEGIN",
            "UPDATE OR FAIL t SET id = id + 3",
            "SELECT rowid, id, v FROM t ORDER BY id",
            "ROLLBACK",
            "UPDATE t SET id = id + 3",
            "SELECT rowid, id, v FROM t ORDER BY id");
    }

    [Fact]
    public void TriggersForeignKeysAndReturning_SeeTheNewRowid()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "CREATE TABLE log(x)",
            "CREATE TRIGGER tb BEFORE UPDATE ON t BEGIN INSERT INTO log VALUES('b:' || OLD.id || '->' || NEW.id); END",
            "CREATE TRIGGER ta AFTER UPDATE ON t BEGIN INSERT INTO log VALUES('a:' || OLD.id || '->' || NEW.id); END",
            "INSERT INTO t VALUES(1, 'a'), (2, 'b')",
            "UPDATE t SET id = id * 10",
            "SELECT * FROM log",
            "UPDATE t SET id = 7 WHERE id = 20 RETURNING id, rowid, v",
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE p(id INTEGER PRIMARY KEY, n)",
            "CREATE TABLE c(pid REFERENCES p(id) ON UPDATE CASCADE, x)",
            "CREATE TABLE r(pid REFERENCES p(id), x)",
            "INSERT INTO p VALUES(1, 'one'), (2, 'two'), (3, 'three')",
            "INSERT INTO c VALUES(1, 'c1'), (2, 'c2')",
            "INSERT INTO r VALUES(3, 'r3')",
            "UPDATE p SET id = 11 WHERE id = 1",
            "UPDATE p SET rowid = 12 WHERE id = 2",
            "SELECT * FROM c ORDER BY x",
            "UPDATE p SET id = 13 WHERE id = 3",
            "SELECT rowid, id, n FROM p ORDER BY id");
    }

    [Fact]
    public void UpdateFrom_CanRemapIntegerPrimaryKeys()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "CREATE TABLE m(old, new)",
            "INSERT INTO t VALUES(1, 'a'), (2, 'b'), (3, 'c')",
            "INSERT INTO m VALUES(1, 500), (3, 501)",
            "UPDATE t SET id = m.new FROM m WHERE t.id = m.old",
            "SELECT rowid, id, v FROM t ORDER BY id");
    }

    [Fact]
    public void UpdateFrom_UpdatesEachTargetRowOnceWithTheLastMatchingRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v, n)",
            "CREATE TABLE s(k, x)",
            "CREATE TABLE log(id, v)",
            "CREATE TRIGGER ta AFTER UPDATE ON t BEGIN INSERT INTO log VALUES(NEW.id, NEW.v); END",
            "INSERT INTO t VALUES(1, 0, 0), (2, 0, 0), (3, 0, 0)",
            "INSERT INTO s VALUES(1, 20), (1, 10), (1, 30), (2, 5)",
            "UPDATE t SET v = v + s.x, n = n + 1 FROM s WHERE s.k = t.id",
            "SELECT changes()",
            "SELECT id, v, n FROM t ORDER BY id",
            "SELECT * FROM log ORDER BY rowid",
            "UPDATE t SET id = id + 100, v = s.x FROM s WHERE s.k = t.id",
            "SELECT changes()",
            "SELECT rowid, id, v, n FROM t ORDER BY id",
            "UPDATE OR REPLACE t SET v = s.x FROM s WHERE s.k + 100 = t.id",
            "SELECT changes()",
            "SELECT rowid, id, v, n FROM t ORDER BY id");
    }

    [Fact]
    public void UpsertThatAssignsTheIntegerPrimaryKey_MovesTheRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT UNIQUE, w)",
            "CREATE INDEX tw ON t(w)",
            "INSERT INTO t VALUES(1, 'a', 10), (2, 'b', 20)",
            "INSERT INTO t VALUES(1, 'x', 0) ON CONFLICT(id) DO UPDATE SET id = 5",
            "SELECT rowid, id, v, w FROM t ORDER BY rowid",
            "SELECT id FROM t WHERE w = 10",
            "INSERT INTO t VALUES(9, 'b', 0) ON CONFLICT(v) DO UPDATE SET id = excluded.id + 1",
            "INSERT INTO t VALUES(5, 'q', 0) ON CONFLICT(id) DO UPDATE SET id = 10",
            "INSERT INTO t VALUES(5, 'q', 0) ON CONFLICT(id) DO UPDATE SET id = NULL",
            "INSERT INTO t VALUES(5, 'q', 0) ON CONFLICT(id) DO UPDATE SET w = 99",
            "SELECT last_insert_rowid()",
            "SELECT rowid, id, v, w FROM t ORDER BY rowid",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void ChangeCountsAndLastInsertRowid_MatchSqlite()
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT UNIQUE)",
            "INSERT INTO t VALUES(1, 'a'), (2, 'b'), (3, 'c')");

        string[] statements =
        [
            "INSERT OR REPLACE INTO t VALUES(2, 'z')",
            "INSERT OR REPLACE INTO t VALUES(9, 'a')",
            "UPDATE t SET id = id + 100",
            "UPDATE OR REPLACE t SET id = 103 WHERE id = 102",
            "UPDATE t SET v = v || 'x'",
        ];
        foreach (string sql in statements)
        {
            Assert.Equal(SqliteNonQuery(harness.Sqlite, sql), SatsaviNonQuery(harness.Satsavi, sql));
            harness.AssertSameRows("SELECT last_insert_rowid()");
            harness.AssertSameRows("SELECT rowid, id, v FROM t ORDER BY id");
        }
    }

    [Fact]
    public void MovedRows_SurviveReopen()
    {
        var (connection, directory) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(directory, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT UNIQUE, w)");
            DbHelper.Exec(connection, "CREATE INDEX tw ON t(w)");
            DbHelper.Exec(connection,
                "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 2000) " +
                "INSERT INTO t SELECT x, 'v' || x, x % 17 FROM c");
            DbHelper.Exec(connection, "UPDATE t SET id = id + 5000 WHERE id % 3 = 0");
            DbHelper.Exec(connection, "UPDATE t SET rowid = rowid + 100000 WHERE w = 5");
            connection.Dispose();

            connection = DbHelper.OpenFile(path);
            Assert.Equal("2000|17131000|17131000|1|106977", string.Join("|",
                DbHelper.Query(connection, "SELECT count(*), sum(id), sum(rowid), min(id), max(id) FROM t")[0]));
            Assert.Equal("5300", DbHelper.Scalar(connection, "SELECT id FROM t WHERE v = 'v300'"));
            Assert.Equal("100005", DbHelper.Scalar(connection, "SELECT id FROM t WHERE v = 'v5'"));
            Assert.Equal("12112941", DbHelper.Scalar(connection, "SELECT sum(id) FROM t WHERE w = 5"));
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void RecordValueThatDisagreesWithTheRowid_IsReportedAndReadsUseTheRowid()
    {
        var (connection, directory) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(directory, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER, v)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(10, 'a'), (2, 'b')");
            DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
            DbHelper.Exec(connection,
                "UPDATE satsavi_master SET sql = 'CREATE TABLE t(id INTEGER PRIMARY KEY, v)' WHERE name = 't'");
            connection.Dispose();

            connection = DbHelper.OpenFile(path);
            Assert.Equal(["1", "2"], DbHelper.Column(connection, "SELECT id FROM t ORDER BY rowid"));
            Assert.Equal("a", DbHelper.Scalar(connection, "SELECT v FROM t WHERE id = 1"));
            Assert.Equal(
                "rowid 1 of table t: INTEGER PRIMARY KEY column id stores 10",
                DbHelper.Scalar(connection, "PRAGMA integrity_check"));

            DbHelper.Exec(connection, "UPDATE t SET id = rowid");
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
            Assert.Equal(["1|a", "2|b"], DbHelper.Query(connection, "SELECT id, v FROM t ORDER BY id")
                .ConvertAll(row => string.Join("|", row)));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static int SqliteNonQuery(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }

    private static int SatsaviNonQuery(SatsaviConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
    }
}
