using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PersistJournalModeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public PersistJournalModeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "persist.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void RepeatedCommits_ReuseTheZeroedJournal()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal("persist", DbHelper.Scalar(connection, "PRAGMA journal_mode=persist"));
            DbHelper.Exec(connection, "CREATE TABLE t(x)");
            for (int i = 1; i <= 5; i++)
                DbHelper.Exec(connection, $"INSERT INTO t VALUES({i})");
            Assert.Equal("1,2,3,4,5", DbHelper.Scalar(connection, "SELECT group_concat(x) FROM t"));
            Assert.True(File.Exists(_path + "-journal"));
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("1,2,3,4,5", DbHelper.Scalar(reopened, "SELECT group_concat(x) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Rollback_AfterEarlierCommits_RestoresPreviousState()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=persist");
            DbHelper.Exec(connection, "CREATE TABLE t(x)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(1)");
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(2)");
            DbHelper.Exec(connection, "ROLLBACK");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(3)");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("1,3", DbHelper.Scalar(reopened, "SELECT group_concat(x) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("persist")]
    [InlineData("truncate")]
    public void EveryTransaction_WritesAJournalHeaderAtOffsetZero(string journalMode)
    {
        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
        DbHelper.Exec(connection, "CREATE TABLE t(x)");
        for (int i = 0; i < 3; i++)
            DbHelper.Exec(connection, $"INSERT INTO t VALUES({i})");

        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "INSERT INTO t VALUES(99)");
        DbHelper.Exec(connection, "UPDATE t SET x = x + 1");
        byte[] journal = ReadShared(_path + "-journal");
        DbHelper.Exec(connection, "ROLLBACK");

        byte[] magic = [0xd9, 0xd5, 0x05, 0xf9, 0x20, 0xa1, 0x63, 0xd7];
        Assert.True(journal.Length >= magic.Length);
        Assert.Equal(magic, journal[..magic.Length]);
        Assert.Equal("0,1,2", DbHelper.Scalar(connection, "SELECT group_concat(x) FROM t"));
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    [Fact]
    public void SecondConnection_OpensDatabaseWithZeroedJournal()
    {
        using SatsaviConnection first = DbHelper.OpenFile(_path);
        DbHelper.Exec(first, "PRAGMA journal_mode=persist");
        DbHelper.Exec(first, "CREATE TABLE t(x)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1)");

        using SatsaviConnection second = DbHelper.OpenFile(_path);
        Assert.Equal("1", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
        DbHelper.Exec(second, "INSERT INTO t VALUES(2)");
        Assert.Equal("2", DbHelper.Scalar(first, "SELECT count(*) FROM t"));
    }
}
