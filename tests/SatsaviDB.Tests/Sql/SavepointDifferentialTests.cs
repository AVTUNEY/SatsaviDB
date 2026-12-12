using Xunit;

namespace SatsaviDB.Tests;

public sealed class SavepointDifferentialTests
{
    [Fact]
    public void SavepointOutsideTransactionStartsOneAndOutermostReleaseCommits()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(x)",
            "SAVEPOINT s1",
            "INSERT INTO t VALUES (1)",
            "ROLLBACK TO s1",
            "SELECT count(*) FROM t",
            "INSERT INTO t VALUES (2)",
            "SAVEPOINT s2",
            "INSERT INTO t VALUES (3)",
            "RELEASE s2",
            "ROLLBACK TO s1",
            "SELECT count(*) FROM t",
            "INSERT INTO t VALUES (4)",
            "RELEASE s1",
            "COMMIT",
            "SELECT x FROM t");
    }

    [Fact]
    public void SavepointInsideBeginDoesNotCommitOnRelease()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(x)",
            "BEGIN",
            "SAVEPOINT a",
            "INSERT INTO t VALUES (5)",
            "RELEASE a",
            "ROLLBACK",
            "SELECT x FROM t",
            "SAVEPOINT q",
            "BEGIN",
            "INSERT INTO t VALUES (6)",
            "COMMIT",
            "SELECT x FROM t",
            "SAVEPOINT q",
            "INSERT INTO t VALUES (7)",
            "ROLLBACK",
            "SELECT x FROM t");
    }

    [Fact]
    public void ReleasingOuterSavepointReleasesInnerOnesAndUnknownNamesFail()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(x)",
            "RELEASE nope",
            "ROLLBACK TO nope",
            "SAVEPOINT A",
            "SAVEPOINT b",
            "INSERT INTO t VALUES (8)",
            "RELEASE a",
            "ROLLBACK TO b",
            "ROLLBACK",
            "SELECT x FROM t",
            "SAVEPOINT outer_sp",
            "SAVEPOINT inner_sp",
            "INSERT INTO t VALUES (9)",
            "ROLLBACK TO outer_sp",
            "RELEASE inner_sp",
            "INSERT INTO t VALUES (10)",
            "RELEASE outer_sp",
            "SELECT x FROM t");
    }

    [Fact]
    public void DuplicateSavepointNamesNest()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(x)",
            "BEGIN",
            "SAVEPOINT a",
            "INSERT INTO t VALUES (1)",
            "SAVEPOINT a",
            "INSERT INTO t VALUES (2)",
            "RELEASE a",
            "SELECT x FROM t",
            "ROLLBACK TO a",
            "SELECT x FROM t",
            "RELEASE a",
            "ROLLBACK TO a",
            "COMMIT",
            "SELECT count(*) FROM t");
    }
}
