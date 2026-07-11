using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalPrototypeTests
{
    [Fact]
    public void PragmaJournalModeWal_EnablesWal()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.db");

        try
        {
            Assert.Equal("delete", DbHelper.Scalar(conn, "PRAGMA journal_mode"));
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode"));
            Assert.True(File.Exists(dbPath + "-wal"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_WithWalFile_ReadsUncheckpointedContent()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.db");
        SatsaviConnection? reopened = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_reopen(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO wal_reopen VALUES (1, 'from wal')");
            Assert.Equal("from wal", DbHelper.Scalar(conn, "SELECT name FROM wal_reopen WHERE id = 1"));
            conn.Dispose();

            Assert.True(File.Exists(dbPath + "-wal"));
            reopened = DbHelper.OpenFile(dbPath);

            Assert.Equal("wal", DbHelper.Scalar(reopened, "PRAGMA journal_mode"));
            Assert.Equal("from wal", DbHelper.Scalar(reopened, "SELECT name FROM wal_reopen WHERE id = 1"));
        }
        finally
        {
            reopened?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalCheckpoint_CopiesFramesToDatabase()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.db");
        SatsaviConnection? reopened = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_checkpointed(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO wal_checkpointed VALUES (1, 'checkpointed')");

            var checkpoint = DbHelper.Query(conn, "PRAGMA wal_checkpoint");
            Assert.Single(checkpoint);
            Assert.Equal("0", checkpoint[0][0]);
            Assert.NotEqual("0", checkpoint[0][1]);
            Assert.Equal(checkpoint[0][1], checkpoint[0][2]);
            conn.Dispose();

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("checkpointed", DbHelper.Scalar(reopened, "SELECT name FROM wal_checkpointed WHERE id = 1"));
        }
        finally
        {
            reopened?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }
}
