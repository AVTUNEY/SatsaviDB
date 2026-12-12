using SatsaviDB.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class WalCheckpointRaceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalCheckpointRaceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "checkpoint-race.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Theory]
    [InlineData(SatsaviCheckpointMode.Passive)]
    [InlineData(SatsaviCheckpointMode.Full)]
    [InlineData(SatsaviCheckpointMode.Restart)]
    [InlineData(SatsaviCheckpointMode.Truncate)]
    public void CommitPublishedAfterTheCheckpointersLastRefresh_StaysCommitted(SatsaviCheckpointMode mode)
    {
        using SatsaviConnection writer = OpenWalWriter();
        var vfs = new DefaultVfs();
        var wal = new Wal();
        Assert.Equal(ResultCode.OK, wal.Open(vfs, _path + "-wal", PageSize(writer)));
        Assert.Equal(ResultCode.OK, vfs.Open(_path, OpenFlags.ReadWrite, out var database, out _));
        try
        {
            DbHelper.Exec(writer, "INSERT INTO t VALUES(2)");
            DbHelper.Exec(writer, "INSERT INTO t VALUES(3)");
            Assert.Equal(ResultCode.OK, wal.Checkpoint(database!, (int)mode, out _, out _));
        }
        finally
        {
            database!.Dispose();
            wal.Close();
        }

        AssertRows("1,2,3", writer);
        DbHelper.Exec(writer, "INSERT INTO t VALUES(4)");
        using SatsaviConnection check = DbHelper.OpenFile(_path);
        AssertRows("1,2,3,4", check);
        Assert.Equal("ok", DbHelper.Scalar(check, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData(SatsaviCheckpointMode.Passive, ResultCode.OK)]
    [InlineData(SatsaviCheckpointMode.Restart, ResultCode.Busy)]
    [InlineData(SatsaviCheckpointMode.Truncate, ResultCode.Busy)]
    public void ReaderStartingWhileACheckpointCopiesPages_KeepsItsSnapshot(
        SatsaviCheckpointMode mode, ResultCode expected)
    {
        using SatsaviConnection writer = OpenWalWriter();
        DbHelper.Exec(writer, "INSERT INTO t VALUES(2)");
        using SatsaviConnection reader = DbHelper.OpenFile(_path);
        var hook = new WalHookVfs(new DefaultVfs());
        var wal = new Wal();
        Assert.Equal(ResultCode.OK, wal.Open(hook, _path + "-wal", PageSize(writer)));
        Assert.Equal(ResultCode.OK, hook.Open(_path, OpenFlags.ReadWrite, out var database, out _));
        try
        {
            hook.ArmBeforeFirstFrameWrite(() =>
            {
                DbHelper.Exec(reader, "BEGIN");
                Assert.Equal("1", DbHelper.Scalar(reader, "SELECT count(*) FROM satsavi_master"));
            });
            var hookedDatabase = new WalHookFile(database!, hook);
            Assert.Equal(expected, wal.Checkpoint(hookedDatabase, (int)mode, out _, out _));
            Assert.True(hook.FrameWriteHookFired);
        }
        finally
        {
            database!.Dispose();
            wal.Close();
        }

        for (int i = 0; i < 5; i++)
            DbHelper.Exec(writer, "UPDATE t SET x = x + 10");
        AssertRows("1,2", reader);
        DbHelper.Exec(reader, "COMMIT");
        AssertRows("51,52", reader);
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    private static int PageSize(SatsaviConnection connection)
        => int.Parse(DbHelper.Scalar(connection, "PRAGMA page_size")!);

    private SatsaviConnection OpenWalWriter()
    {
        SatsaviConnection writer = DbHelper.OpenFile(_path);
        writer.WalAutoCheckpoint = 0;
        Assert.Equal("wal", DbHelper.Scalar(writer, "PRAGMA journal_mode=wal"));
        DbHelper.Exec(writer, "CREATE TABLE t(x)");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(1)");
        return writer;
    }

    private static void AssertRows(string expected, SatsaviConnection connection)
        => Assert.Equal(expected, DbHelper.Scalar(connection, "SELECT group_concat(x) FROM (SELECT x FROM t ORDER BY x)"));
}
