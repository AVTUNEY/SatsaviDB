using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RollbackVisibilityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public RollbackVisibilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "rollback.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Theory]
    [InlineData("wal", "INSERT INTO t VALUES(2)")]
    [InlineData("wal", "UPDATE t SET x = 20 WHERE x = 1")]
    [InlineData("wal", "DELETE FROM t")]
    [InlineData("delete", "INSERT INTO t VALUES(2)")]
    [InlineData("delete", "UPDATE t SET x = 20 WHERE x = 1")]
    [InlineData("truncate", "INSERT INTO t VALUES(2)")]
    public void SqlRollback_DiscardsChangesInSameConnectionAndOnDisk(string journalMode, string change)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            DbHelper.Exec(connection, "CREATE TABLE t(x)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(1)");

            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, change);
            DbHelper.Exec(connection, "ROLLBACK");

            Assert.Equal("1", DbHelper.Scalar(connection, "SELECT group_concat(x) FROM t"));
            DbHelper.Exec(connection, "INSERT INTO t VALUES(3)");
            Assert.Equal("1,3", DbHelper.Scalar(connection, "SELECT group_concat(x) FROM t"));
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("1,3", DbHelper.Scalar(reopened, "SELECT group_concat(x) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void ApiTransactionRollback_DoesNotLeakIntoLaterCommit(string journalMode)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
            DbHelper.Exec(connection, "CREATE TABLE t(x)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(1)");

            using (SatsaviTransaction transaction = connection.BeginTransaction())
            {
                DbHelper.Exec(connection, "INSERT INTO t VALUES(2)");
                transaction.Rollback();
            }

            DbHelper.Exec(connection, "INSERT INTO t VALUES(3)");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("1,3", DbHelper.Scalar(reopened, "SELECT group_concat(x) FROM t"));
    }

    [Fact]
    public void WalRollback_IsInvisibleToOtherConnection()
    {
        using SatsaviConnection writer = DbHelper.OpenFile(_path);
        DbHelper.Exec(writer, "PRAGMA journal_mode=wal");
        DbHelper.Exec(writer, "CREATE TABLE t(x)");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(1)");
        using SatsaviConnection reader = DbHelper.OpenFile(_path);

        DbHelper.Exec(writer, "BEGIN");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(2)");
        DbHelper.Exec(writer, "ROLLBACK");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(3)");

        Assert.Equal("1,3", DbHelper.Scalar(reader, "SELECT group_concat(x) FROM t"));
    }
}
