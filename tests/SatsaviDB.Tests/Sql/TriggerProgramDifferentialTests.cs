using System;
using System.Threading;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class TriggerProgramDifferentialTests
{
    [Fact]
    public void RecursiveTriggersPragma_DefaultsOffAndParsesBooleans()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA recursive_triggers",
            "PRAGMA recursive_triggers = on",
            "PRAGMA recursive_triggers",
            "PRAGMA recursive_triggers = false",
            "PRAGMA recursive_triggers",
            "PRAGMA recursive_triggers = 'yes'",
            "PRAGMA recursive_triggers",
            "PRAGMA recursive_triggers = 'off'",
            "PRAGMA recursive_triggers",
            "PRAGMA recursive_triggers = 2",
            "PRAGMA recursive_triggers",
            "PRAGMA recursive_triggers = 'nonsense'",
            "PRAGMA recursive_triggers");
    }

    [Fact]
    public void RecursiveTriggers_FireOnlyWhenThePragmaIsOn()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE c(n)",
            "CREATE TRIGGER rc AFTER INSERT ON c WHEN NEW.n < 5 BEGIN INSERT INTO c VALUES(NEW.n + 1); END",
            "INSERT INTO c VALUES(1)",
            "SELECT n FROM c ORDER BY rowid",
            "PRAGMA recursive_triggers = ON",
            "INSERT INTO c VALUES(10)",
            "INSERT INTO c VALUES(1)",
            "SELECT n FROM c ORDER BY rowid",
            "CREATE TABLE a(x)",
            "CREATE TABLE b(x)",
            "CREATE TRIGGER ta AFTER INSERT ON a WHEN NEW.x < 6 BEGIN INSERT INTO b VALUES(NEW.x + 1); END",
            "CREATE TRIGGER tb AFTER INSERT ON b BEGIN INSERT INTO a VALUES(NEW.x + 1); END",
            "PRAGMA recursive_triggers = OFF",
            "INSERT INTO a VALUES(1)",
            "SELECT 'a', x FROM a UNION ALL SELECT 'b', x FROM b ORDER BY 1, 2",
            "PRAGMA recursive_triggers = ON",
            "INSERT INTO a VALUES(1)",
            "SELECT 'a', x FROM a UNION ALL SELECT 'b', x FROM b ORDER BY 1, 2");
    }

    [Fact]
    public void UnboundedRecursion_FailsWithTooManyLevels()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA recursive_triggers = ON",
            "CREATE TABLE d(n)",
            "CREATE TRIGGER rd AFTER INSERT ON d BEGIN INSERT INTO d VALUES(NEW.n + 1); END",
            "INSERT INTO d VALUES(1)",
            "SELECT count(*) FROM d",
            "INSERT INTO d SELECT 5 WHERE 0",
            "SELECT count(*) FROM d");
    }

    [Fact]
    public void UnboundedRecursion_OnASmallStackFailsInsteadOfOverflowing()
    {
        string? outcome = null;
        var worker = new Thread(() =>
        {
            using var connection = DbHelper.OpenTemporaryFile();
            DbHelper.Exec(connection, "PRAGMA recursive_triggers = ON");
            DbHelper.Exec(connection, "CREATE TABLE d(n)");
            DbHelper.Exec(connection, "CREATE TRIGGER rd AFTER INSERT ON d BEGIN INSERT INTO d VALUES(NEW.n + 1); END");
            try
            {
                DbHelper.Exec(connection, "INSERT INTO d VALUES(1)");
                outcome = "no error";
            }
            catch (SatsaviException exception)
            {
                outcome = exception.Message + "|" + DbHelper.Scalar(connection, "SELECT count(*) FROM d");
            }
        }, 1024 * 1024);
        worker.Start();
        worker.Join();

        Assert.Equal("too many levels of trigger recursion|0", outcome);
    }

    [Fact]
    public void LastInsertRowid_IsScopedToTheTriggerProgram()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "CREATE TABLE log(id INTEGER PRIMARY KEY, x, y)",
            "INSERT INTO log VALUES(100, 'seed', 0)",
            "CREATE TRIGGER ta AFTER INSERT ON t BEGIN " +
            "INSERT INTO log(x, y) VALUES('a', last_insert_rowid()); " +
            "INSERT INTO log(x, y) VALUES('b', last_insert_rowid()); END",
            "CREATE TRIGGER tb BEFORE INSERT ON t BEGIN INSERT INTO log(x, y) VALUES('before', last_insert_rowid()); END",
            "INSERT INTO t VALUES(5, 'a')",
            "SELECT last_insert_rowid()",
            "INSERT INTO t VALUES(7, 'b'), (9, 'c')",
            "SELECT last_insert_rowid()",
            "CREATE TABLE u(id INTEGER PRIMARY KEY, v)",
            "CREATE TRIGGER tu AFTER UPDATE ON u BEGIN " +
            "INSERT INTO log(x, y) VALUES('u', last_insert_rowid()); SELECT changes(); " +
            "INSERT INTO log(x, y) VALUES('u2', changes()); END",
            "INSERT INTO u VALUES(50, 1)",
            "UPDATE u SET v = 2",
            "SELECT last_insert_rowid(), changes()",
            "CREATE VIEW vw AS SELECT * FROM u",
            "CREATE TRIGGER ti INSTEAD OF INSERT ON vw BEGIN INSERT INTO u VALUES(NEW.id, NEW.v); " +
            "INSERT INTO log(x, y) VALUES('vi', last_insert_rowid()); END",
            "INSERT INTO vw VALUES(60, 1)",
            "SELECT last_insert_rowid()",
            "SELECT * FROM log ORDER BY id");
    }

    [Fact]
    public void LastInsertRowid_DoesNotMoveWhenARowFailsAUniqueCheck()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v UNIQUE)",
            "INSERT INTO t VALUES(5, 'a')",
            "INSERT INTO t VALUES(6, 'a')",
            "SELECT last_insert_rowid()",
            "INSERT OR IGNORE INTO t VALUES(7, 'a')",
            "SELECT last_insert_rowid()",
            "INSERT INTO t VALUES(8, 'b'), (9, 'b')",
            "SELECT last_insert_rowid()",
            "INSERT OR FAIL INTO t VALUES(10, 'c'), (11, 'c')",
            "SELECT last_insert_rowid()",
            "INSERT INTO t VALUES(12, 'd') ON CONFLICT(v) DO UPDATE SET v = 'c'",
            "SELECT last_insert_rowid()",
            "UPDATE t SET v = 'a' WHERE id = 10",
            "SELECT last_insert_rowid()",
            "SELECT * FROM t ORDER BY id");
    }
}
