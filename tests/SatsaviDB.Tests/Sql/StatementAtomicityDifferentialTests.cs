using Xunit;

namespace SatsaviDB.Tests;

public sealed class StatementAtomicityDifferentialTests
{
    public static TheoryData<string?> JournalModes => new() { null, "WAL", "DELETE", "TRUNCATE", "PERSIST", "MEMORY" };

    [Theory]
    [MemberData(nameof(JournalModes))]
    public void FailedUniqueInsert_LeavesNoRow(string? journalMode)
    {
        SqliteScriptDifferential.AssertSameTranscriptInMode(journalMode,
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b UNIQUE, c)",
            "CREATE UNIQUE INDEX t_c ON t(c)",
            "INSERT INTO t VALUES(1, 'x', 'p')",
            "INSERT INTO t VALUES(2, 'x', 'q')",
            "INSERT INTO t VALUES(3, 'y', 'p')",
            "INSERT INTO t VALUES(1, 'z', 'r')",
            "SELECT * FROM t ORDER BY a",
            "SELECT count(*) FROM t WHERE b = 'x'",
            "SELECT count(*) FROM t WHERE c = 'p'",
            "INSERT INTO t VALUES(4, 'x2', 'q')",
            "SELECT * FROM t ORDER BY a");
    }

    [Theory]
    [MemberData(nameof(JournalModes))]
    public void FailedStatementInsideTransaction_RollsBackOnlyThatStatement(string? journalMode)
    {
        SqliteScriptDifferential.AssertSameTranscriptInMode(journalMode,
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b UNIQUE, c)",
            "CREATE UNIQUE INDEX t_c ON t(c)",
            "INSERT INTO t VALUES(1, 'x', 'p')",
            "BEGIN",
            "INSERT INTO t VALUES(5, 'v', 'v')",
            "INSERT INTO t VALUES(2, 'x', 'q')",
            "INSERT INTO t VALUES(3, 'y', 'p')",
            "INSERT INTO t VALUES(1, 'z', 'r')",
            "INSERT INTO t VALUES(6, 'w', 'w'), (7, 'x', 'k')",
            "UPDATE t SET b = 'x' WHERE a = 5",
            "INSERT INTO t VALUES(8, 'm', 'm')",
            "COMMIT",
            "SELECT * FROM t ORDER BY a",
            "SELECT b FROM t WHERE b >= 'a' ORDER BY b",
            "SELECT c FROM t WHERE c >= 'a' ORDER BY c");
    }

    [Fact]
    public void FailedMultiRowStatements_AreAtomicInAutocommit()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE w(a INTEGER PRIMARY KEY, b UNIQUE)",
            "CREATE TABLE u(a INTEGER PRIMARY KEY, b NOT NULL)",
            "INSERT INTO w VALUES(1, 'a'), (2, 'b')",
            "UPDATE w SET b = 'z'",
            "SELECT * FROM w ORDER BY a",
            "INSERT INTO w VALUES(3, 'c'), (4, 'a')",
            "INSERT INTO u VALUES(1, 1), (2, NULL)",
            "SELECT * FROM w ORDER BY a",
            "SELECT * FROM u",
            "INSERT OR IGNORE INTO w VALUES(3, 'z'), (4, 'a'), (5, 'q')",
            "SELECT * FROM w ORDER BY a");
    }

    [Fact]
    public void FailedStatement_UndoesTriggerWrites()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b UNIQUE)",
            "CREATE TABLE log(x)",
            "CREATE TRIGGER t_ai AFTER INSERT ON t BEGIN INSERT INTO log VALUES(new.a); END",
            "INSERT INTO t VALUES(1, 'x')",
            "INSERT INTO t VALUES(2, 'y'), (3, 'x')",
            "BEGIN",
            "INSERT INTO t VALUES(4, 'z'), (5, 'x')",
            "INSERT INTO t VALUES(6, 'w')",
            "COMMIT",
            "SELECT * FROM t ORDER BY a",
            "SELECT x FROM log ORDER BY x");
    }

    [Fact]
    public void FailedStatementInsideSavepoint_KeepsSavepointUsable()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b UNIQUE)",
            "BEGIN",
            "INSERT INTO t VALUES(1, 'a')",
            "SAVEPOINT s1",
            "INSERT INTO t VALUES(2, 'b')",
            "INSERT INTO t VALUES(3, 'c'), (4, 'a')",
            "INSERT INTO t VALUES(5, 'e')",
            "ROLLBACK TO s1",
            "INSERT INTO t VALUES(6, 'f')",
            "RELEASE s1",
            "COMMIT",
            "SELECT * FROM t ORDER BY a");
    }

    [Fact]
    public void FailedStatement_IsNotCommittedByTheNextStatement()
    {
        var (connection, directory) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = System.IO.Path.Combine(directory, "test.satsavi");
            DbHelper.Exec(connection, "CREATE TABLE t(a INTEGER PRIMARY KEY, b UNIQUE)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(1, 'a')");
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO t VALUES(2, 'b'), (3, 'a')"));
            DbHelper.Exec(connection, "INSERT INTO t VALUES(4, 'd')");
            connection.Dispose();

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal(new[] { "1", "4" }, DbHelper.Column(reopened, "SELECT a FROM t ORDER BY a").ToArray());
            Assert.Equal(new[] { "a", "d" }, DbHelper.Column(reopened, "SELECT b FROM t WHERE b >= 'a' ORDER BY b").ToArray());
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void RolledBackInserts_DoNotLeaveRowidGaps()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(v)",
            "INSERT INTO t VALUES('a')",
            "BEGIN",
            "INSERT INTO t VALUES('b')",
            "ROLLBACK",
            "INSERT INTO t VALUES('c')",
            "CREATE UNIQUE INDEX tu ON t(v)",
            "INSERT INTO t VALUES('d'), ('a')",
            "INSERT INTO t VALUES('e')",
            "BEGIN",
            "SAVEPOINT s",
            "INSERT INTO t VALUES('f')",
            "ROLLBACK TO s",
            "INSERT INTO t VALUES('g')",
            "COMMIT",
            "SELECT rowid, v FROM t ORDER BY rowid");
    }
}
