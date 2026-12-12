using Xunit;

namespace SatsaviDB.Tests;

public sealed class TriggerRaiseDifferentialTests
{
    public static TheoryData<string> Timings() => new() { "BEFORE", "AFTER" };

    [Theory]
    [MemberData(nameof(Timings))]
    public void RaiseIgnore_SkipsTheRowAndTheRestOfTheTrigger(string timing)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            "CREATE TABLE log(e)",
            $"CREATE TRIGGER gi {timing} INSERT ON t WHEN new.v = 'skip' BEGIN INSERT INTO log VALUES('before'); SELECT RAISE(IGNORE); INSERT INTO log VALUES('after'); END",
            $"CREATE TRIGGER gu {timing} UPDATE ON t WHEN new.v = 'skip' BEGIN SELECT RAISE(IGNORE); INSERT INTO log VALUES('u'); END",
            $"CREATE TRIGGER gd {timing} DELETE ON t WHEN old.v = 'keep' BEGIN SELECT RAISE(IGNORE); INSERT INTO log VALUES('d'); END",
            "INSERT INTO t VALUES(1, 'a'), (2, 'skip'), (3, 'keep'), (4, 'b')",
            "SELECT changes()",
            "UPDATE t SET v = CASE id WHEN 1 THEN 'skip' ELSE v || '2' END WHERE id IN (1, 4)",
            "SELECT changes()",
            "INSERT INTO t VALUES(4, 'skip') ON CONFLICT(id) DO UPDATE SET v = 'skip'",
            "SELECT * FROM t ORDER BY id",
            "DELETE FROM t",
            "SELECT changes()",
            "SELECT * FROM t ORDER BY id",
            "SELECT * FROM log",
            "PRAGMA integrity_check");
    }

    [Theory]
    [InlineData("ABORT", "BEFORE")]
    [InlineData("ABORT", "AFTER")]
    [InlineData("FAIL", "BEFORE")]
    [InlineData("FAIL", "AFTER")]
    [InlineData("ROLLBACK", "BEFORE")]
    [InlineData("ROLLBACK", "AFTER")]
    public void RaiseErrors_UseTheRequestedRollbackScope(string how, string timing)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            $"CREATE TRIGGER g {timing} INSERT ON t WHEN new.v = 'bad' BEGIN SELECT RAISE({how}, 'refused row'); END",
            $"CREATE TRIGGER u {timing} UPDATE ON t WHEN new.v = 'bad' BEGIN SELECT RAISE({how}, 'refused update'); END",
            "INSERT INTO t VALUES(1, 'a'), (2, 'bad'), (3, 'c')",
            "SELECT * FROM t ORDER BY id",
            "BEGIN",
            "INSERT INTO t VALUES(10, 'x')",
            "INSERT INTO t VALUES(11, 'y'), (12, 'bad'), (13, 'z')",
            "SELECT * FROM t ORDER BY id",
            "UPDATE t SET v = CASE id WHEN 10 THEN 'q' ELSE 'bad' END",
            "SELECT * FROM t ORDER BY id",
            "COMMIT",
            "SELECT * FROM t ORDER BY id");
    }

    [Fact]
    public void RaiseIgnore_InNestedTrigger_SkipsOnlyTheInnerStatementsRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE a(v)",
            "CREATE TABLE b(v)",
            "CREATE TRIGGER ta AFTER INSERT ON a BEGIN INSERT INTO b VALUES(new.v); INSERT INTO b VALUES('end'); END",
            "CREATE TRIGGER tb BEFORE INSERT ON b WHEN new.v = 1 BEGIN SELECT RAISE(IGNORE); END",
            "INSERT INTO a VALUES(1), (2)",
            "SELECT * FROM a",
            "SELECT * FROM b");
    }

    [Fact]
    public void RaiseOnView_InsteadOfTrigger()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(v)",
            "CREATE VIEW w AS SELECT v FROM t",
            "CREATE TRIGGER iw INSTEAD OF INSERT ON w BEGIN SELECT RAISE(IGNORE) WHERE new.v = 1; INSERT INTO t VALUES(new.v); END",
            "INSERT INTO w VALUES(1), (2)",
            "SELECT * FROM t");
    }

    [Fact]
    public void Raise_OutsideATrigger_IsAnError()
    {
        SqliteScriptDifferential.AssertSameTranscript("SELECT RAISE(ABORT, 'x')");
    }
}

public sealed class TriggerWhenDifferentialTests
{
    [Fact]
    public void When_IsEvaluatedOncePerFiredTrigger()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(v)",
            "CREATE TABLE gate(open)",
            "CREATE TABLE log(e)",
            "INSERT INTO gate VALUES(1)",
            "CREATE TRIGGER g AFTER INSERT ON t WHEN (SELECT open FROM gate) BEGIN UPDATE gate SET open = 0; INSERT INTO log VALUES(new.v); END",
            "INSERT INTO t VALUES('a'), ('b')",
            "SELECT * FROM log",
            "SELECT * FROM gate");
    }

    [Fact]
    public void RowValues_StayVisibleAfterANestedTrigger()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE a(v)",
            "CREATE TABLE b(k, v)",
            "CREATE TABLE c(v)",
            "INSERT INTO b VALUES(1, 'old'), (2, 'old')",
            "CREATE TRIGGER tb AFTER UPDATE ON b BEGIN INSERT INTO c VALUES(new.k || old.v || new.v); END",
            "CREATE TRIGGER ta AFTER INSERT ON a BEGIN UPDATE b SET v = (SELECT new.v || b.k WHERE new.v IS NOT NULL); INSERT INTO c VALUES('end ' || new.v); END",
            "INSERT INTO a VALUES('x'), ('y')",
            "SELECT * FROM b",
            "SELECT * FROM c");
    }
}
