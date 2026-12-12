using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class WalWriterCacheRefreshTests : IDisposable
{
    private const int AlternatingInserts = 40;
    private readonly string _tempDir;
    private readonly string _path;

    public WalWriterCacheRefreshTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "writer-cache.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void AlternatingAutocommitWriters_ReadEachChangedPageOncePerStatement()
    {
        var metrics = new CountingVfsMetrics();
        using SatsaviConnection first = OpenCounted(metrics);
        using SatsaviConnection second = OpenCounted(metrics);
        DbHelper.Exec(first, "CREATE TABLE t(id INTEGER PRIMARY KEY, writer INTEGER)");
        Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
        using SatsaviCommand insertFirst = PrepareInsert(first, writer: 1);
        using SatsaviCommand insertSecond = PrepareInsert(second, writer: 2);
        insertFirst.Parameters[0].Value = -2L;
        insertFirst.ExecuteNonQuery();
        insertSecond.Parameters[0].Value = -1L;
        insertSecond.ExecuteNonQuery();

        CountingVfsSnapshot before = metrics.Snapshot();
        for (long id = 1; id <= AlternatingInserts; id++)
        {
            SatsaviCommand insert = id % 2 == 0 ? insertSecond : insertFirst;
            insert.Parameters[0].Value = id;
            Assert.Equal(1, insert.ExecuteNonQuery());
        }
        CountingVfsSnapshot delta = metrics.Snapshot() - before;

        Assert.True(delta.ReadCalls <= 2 * AlternatingInserts,
            $"{delta.ReadCalls} reads for {AlternatingInserts} alternating single-page inserts");
        string expected = (AlternatingInserts + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, DbHelper.Scalar(first, "SELECT count(*) FROM t"));
        Assert.Equal(expected, DbHelper.Scalar(second, "SELECT count(*) FROM t"));
        Assert.Equal("20", DbHelper.Scalar(first, "SELECT count(*) FROM t WHERE writer = 2 AND id > 0"));
        AssertIntegrity();
    }

    [Fact]
    public void AlternatingAutocommitWriters_SeeRemoteDdlAndRowsAfterRefreshedBegin()
    {
        using SatsaviConnection first = OpenWal();
        using SatsaviConnection second = OpenWal();
        DbHelper.Exec(first, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");

        for (int round = 0; round < 8; round++)
        {
            DbHelper.Exec(first, $"INSERT INTO t VALUES({round * 2}, '{new string('a', 900)}')");
            DbHelper.Exec(second, $"INSERT INTO t VALUES({round * 2 + 1}, '{new string('b', 900)}')");
        }
        DbHelper.Exec(second, "ALTER TABLE t ADD COLUMN extra INTEGER DEFAULT 7");
        DbHelper.Exec(first, "INSERT INTO t(id, v, extra) VALUES(100, 'x', 8)");
        DbHelper.Exec(second, "CREATE INDEX t_extra ON t(extra)");
        DbHelper.Exec(first, "INSERT INTO t(id, v, extra) VALUES(101, 'y', 9)");

        Assert.Equal("18", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
        Assert.Equal("129", DbHelper.Scalar(second, "SELECT sum(extra) FROM t"));
        Assert.Equal("1", DbHelper.Scalar(first, "SELECT count(*) FROM t WHERE extra = 9"));
        AssertIntegrity();
    }

    [Fact]
    public void WriteThatFailsToCompile_LeavesLaterStatementsCurrent()
    {
        using SatsaviConnection first = OpenWal();
        using SatsaviConnection second = OpenWal();
        DbHelper.Exec(first, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1, 'first')");

        Assert.ThrowsAny<SatsaviException>(() => DbHelper.Exec(first, "INSERT INTO t VALUES(2, 'x', 'too many')"));
        for (int id = 10; id < 40; id++)
            DbHelper.Exec(second, $"INSERT INTO t VALUES({id}, '{new string('s', 600)}')");
        DbHelper.Exec(first, "REINDEX");
        DbHelper.Exec(first, "INSERT INTO t VALUES(2, 'second')");

        Assert.Equal("32", DbHelper.Scalar(first, "SELECT count(*) FROM t"));
        Assert.Equal("32", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
        AssertIntegrity();
    }

    private void AssertIntegrity()
    {
        using SatsaviConnection check = OpenWal();
        Assert.Equal("ok", DbHelper.Scalar(check, "PRAGMA integrity_check"));
    }

    private SatsaviConnection OpenCounted(CountingVfsMetrics metrics)
    {
        SatsaviConnection.VirtualFileSystemFactory = _ => new CountingVfs(new DefaultVfs(), metrics);
        try
        {
            return OpenWal();
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
        }
    }

    private SatsaviConnection OpenWal()
    {
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        Assert.Equal("wal", DbHelper.Scalar(connection, "PRAGMA journal_mode=WAL"));
        DbHelper.Exec(connection, "PRAGMA synchronous=FULL");
        return connection;
    }

    private static SatsaviCommand PrepareInsert(SatsaviConnection connection, int writer)
    {
        SatsaviCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO t(id, writer) VALUES (?1, ?2)";
        command.Parameters.AddWithValue("?1", 0L);
        command.Parameters.AddWithValue("?2", writer);
        command.Prepare();
        return command;
    }
}
