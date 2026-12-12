using System;
using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PrimaryKeyIndexDifferentialTests
{
    [Fact]
    public void TextPrimaryKey_RejectsDuplicatesAndHonoursConflictClauses()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a TEXT PRIMARY KEY, b)",
            "INSERT INTO t VALUES('x', 1)",
            "INSERT INTO t VALUES('x', 2)",
            "INSERT OR IGNORE INTO t VALUES('x', 3)",
            "SELECT * FROM t ORDER BY a, b",
            "INSERT OR REPLACE INTO t VALUES('x', 4)",
            "SELECT * FROM t ORDER BY a, b",
            "INSERT INTO t VALUES('x', 5) ON CONFLICT(a) DO UPDATE SET b = 50",
            "INSERT INTO t VALUES('x', 6) ON CONFLICT DO NOTHING",
            "INSERT OR FAIL INTO t VALUES('x', 7)",
            "INSERT INTO t VALUES(NULL, 8)",
            "INSERT INTO t VALUES(NULL, 9)",
            "INSERT INTO t VALUES('y', 10)",
            "UPDATE t SET a = 'x' WHERE a = 'y'",
            "SELECT * FROM t ORDER BY a, b",
            "SELECT b FROM t WHERE a = 'x'");
    }

    [Fact]
    public void CompositePrimaryKey_RejectsDuplicates()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE c(a, b, c, PRIMARY KEY(a, b))",
            "INSERT INTO c VALUES(1, 2, 3)",
            "INSERT INTO c VALUES(1, 2, 4)",
            "INSERT INTO c VALUES(1, 3, 4)",
            "UPDATE c SET b = 2 WHERE b = 3",
            "INSERT INTO c VALUES(1, 2, 5) ON CONFLICT(a, b) DO UPDATE SET c = excluded.c",
            "SELECT * FROM c ORDER BY a, b",
            "CREATE TABLE c2(a, b, PRIMARY KEY(a, nosuch))");
    }

    [Fact]
    public void TableConstraintPrimaryKeyAndRedundantUnique_RejectDuplicates()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE p(a TEXT, b, PRIMARY KEY(a))",
            "INSERT INTO p VALUES('k', 1)",
            "INSERT INTO p VALUES('k', 2)",
            "CREATE TABLE q(a TEXT PRIMARY KEY, b, UNIQUE(a))",
            "INSERT INTO q VALUES('k', 1)",
            "INSERT INTO q VALUES('k', 2)",
            "SELECT * FROM p",
            "SELECT * FROM q");
    }

    [Fact]
    public void PrimaryKeyIndex_FollowsAlterTable()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a TEXT PRIMARY KEY, b)",
            "INSERT INTO t VALUES('x', 1)",
            "ALTER TABLE t RENAME TO t2",
            "INSERT INTO t2 VALUES('x', 2)",
            "ALTER TABLE t2 ADD COLUMN c",
            "INSERT INTO t2 VALUES('x', 3, 1)",
            "ALTER TABLE t2 RENAME COLUMN a TO k",
            "INSERT INTO t2 VALUES('x', 4, 1)",
            "INSERT INTO t2 VALUES('y', 5, 1)",
            "SELECT * FROM t2 ORDER BY k");
    }

    [Fact]
    public void WithoutRowidPrimaryKey_KeepsEveryDistinctKey()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE w(a TEXT PRIMARY KEY, b) WITHOUT ROWID",
            "INSERT INTO w VALUES('x', 1)",
            "INSERT INTO w VALUES('x', 2)",
            "INSERT INTO w VALUES('y', 2)",
            "INSERT INTO w VALUES('z', 3)",
            "SELECT * FROM w ORDER BY a",
            "DELETE FROM w WHERE a = 'y'",
            "UPDATE w SET b = 10 WHERE a = 'z'",
            "SELECT * FROM w ORDER BY a",
            "CREATE TABLE w2(a, b, c, PRIMARY KEY(a, b)) WITHOUT ROWID",
            "INSERT INTO w2 VALUES(1, 1, 1)",
            "INSERT INTO w2 VALUES(1, 2, 1)",
            "INSERT INTO w2 VALUES(1, 2, 3)",
            "SELECT * FROM w2 ORDER BY a, b",
            "CREATE TABLE w3(a INTEGER PRIMARY KEY, b) WITHOUT ROWID",
            "INSERT INTO w3 VALUES(1, 1)",
            "INSERT INTO w3 VALUES(1, 2)",
            "INSERT INTO w3 VALUES(2, 2)",
            "SELECT * FROM w3 ORDER BY a");
    }

    [Fact]
    public void PrimaryKeyIndex_IsRebuiltAfterReopen()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "pk.satsavi");
        try
        {
            using (var connection = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(connection, "CREATE TABLE t(a TEXT PRIMARY KEY, b)");
                DbHelper.Exec(connection, "CREATE TABLE s(a TEXT PRIMARY KEY)");
                DbHelper.Exec(connection, "INSERT INTO t VALUES('x', 1)");
                DbHelper.Exec(connection, "INSERT INTO s VALUES('x')");
            }

            using var reopened = DbHelper.OpenFile(path);
            var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO t VALUES('x', 2)"));
            Assert.Equal("UNIQUE constraint failed: t.a", error.Message);
            Assert.Equal(ExtendedResultCode.ConstraintPrimaryKey, error.SatsaviExtendedErrorCode);
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO s VALUES('x')"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void FileWithDuplicatePrimaryKeysFromOlderBuild_OpensAndIntegrityCheckReportsThem()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        string path = Path.Combine(directory, "legacy.satsavi");
        try
        {
            using (var connection = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(connection, "CREATE TABLE t(a TEXT, b)");
                DbHelper.Exec(connection, "INSERT INTO t VALUES('x', 1)");
                DbHelper.Exec(connection, "INSERT INTO t VALUES('x', 2)");
                DbHelper.Exec(connection, "INSERT INTO t VALUES('y', 3)");
                DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
                DbHelper.Exec(connection,
                    "UPDATE satsavi_master SET sql = 'CREATE TABLE t(a TEXT PRIMARY KEY, b)' WHERE type = 'table' AND name = 't'");
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal(new[] { "1", "2", "3" }, DbHelper.Column(reopened, "SELECT b FROM t ORDER BY b"));
            Assert.Equal("non-unique entry in index satsavi_autoindex_t_a", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO t VALUES('y', 4)"));
            DbHelper.Exec(reopened, "DELETE FROM t WHERE b = 2");
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }
}
