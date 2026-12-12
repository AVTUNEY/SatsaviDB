using Xunit;

namespace SatsaviDB.Tests;

public sealed class ConstraintResultCodeDifferentialTests
{
    [Fact]
    public void ConstraintFailures_ReportSqliteResultCodes()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b UNIQUE, c NOT NULL, d CHECK (d > 0), e, f)",
            "CREATE UNIQUE INDEX t_ef ON t(e, f)",
            "INSERT INTO t VALUES(1, 'x', 1, 1, 1, 1)",
            "INSERT INTO t VALUES(1, 'y', 1, 1, 2, 2)",
            "INSERT INTO t VALUES(2, 'x', 1, 1, 2, 2)",
            "INSERT INTO t VALUES(2, 'y', NULL, 1, 2, 2)",
            "INSERT INTO t VALUES(2, 'y', 1, -1, 2, 2)",
            "INSERT INTO t VALUES(2, 'y', 1, 1, 1, 1)",
            "INSERT INTO t VALUES(2, 'y', 1, 1, 1, 2)",
            "UPDATE t SET b = 'x' WHERE a = 2",
            "UPDATE t SET c = NULL",
            "UPDATE t SET d = 0",
            "SELECT * FROM t ORDER BY a");
    }

    [Fact]
    public void CheckFailure_NamesTheConstraintOrItsExpression()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE k(a CHECK (a >= 0), b CONSTRAINT b_small CHECK (b < 10), c, CHECK (c <> 'bad'), CONSTRAINT pair CHECK (a <= b))",
            "INSERT INTO k VALUES(-1, 1, 'x')",
            "INSERT INTO k VALUES(1, 11, 'x')",
            "INSERT INTO k VALUES(1, 2, 'bad')",
            "INSERT INTO k VALUES(5, 2, 'x')",
            "INSERT INTO k VALUES(1, 2, 'x')",
            "SELECT * FROM k");
    }

    [Fact]
    public void StrictTypeFailure_ReportsDatatypeConstraint()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE s(a INTEGER, b TEXT) STRICT",
            "INSERT INTO s VALUES('abc', 'x')",
            "INSERT INTO s VALUES(1, 'x')",
            "UPDATE s SET a = 'zz'",
            "SELECT * FROM s");
    }

    [Fact]
    public void ForeignKeyFailure_ReportsForeignKeyConstraint()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "PRAGMA foreign_keys = ON",
            "CREATE TABLE p(id INTEGER PRIMARY KEY)",
            "CREATE TABLE c(pid REFERENCES p(id))",
            "INSERT INTO c VALUES(5)",
            "SELECT count(*) FROM c");
    }
}
