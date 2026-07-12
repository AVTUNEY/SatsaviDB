using System.Buffers.Binary;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ProductionStorageTests
{
    [Fact]
    public void Open_RejectsUnsupportedReadVersion()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE versioned(id INTEGER PRIMARY KEY)");
            connection.Dispose();

            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                file.Position = DbHeader.ReadVersionOffset;
                file.WriteByte(99);
                file.Flush(true);
            }

            using var reopened = new SatsaviConnection(path);
            Assert.Throws<SatsaviException>(() => reopened.Open());
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Open_RejectsFutureSchemaFormat()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE versioned(id INTEGER PRIMARY KEY)");
            connection.Dispose();

            Span<byte> value = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(value, (uint)FileFormatVersion.Current + 1);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                file.Position = DbHeader.SchemaFormatOffset;
                file.Write(value);
                file.Flush(true);
            }

            using var reopened = new SatsaviConnection(path);
            Assert.Throws<SatsaviException>(() => reopened.Open());
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void VerifyIntegrityOnOpen_AcceptsHealthyDatabase()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE healthy(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO healthy VALUES (1, 'ok')");
            connection.Dispose();

            using var verified = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            verified.Open();
            Assert.Equal("ok", DbHelper.Scalar(verified, "SELECT value FROM healthy WHERE id = 1"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void BackupDatabase_IncludesCommittedWalContent()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string backupPath = Path.Combine(tempDir, "backup.satsavi");
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "CREATE TABLE backed_up(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO backed_up VALUES (1, 'from-wal')");

            connection.BackupDatabase(backupPath);

            using var backup = DbHelper.OpenFile(backupPath);
            Assert.Equal("from-wal", DbHelper.Scalar(backup,
                "SELECT value FROM backed_up WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(backup, "PRAGMA integrity_check"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }
}
