using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class WalOpenReconciliationRaceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalOpenReconciliationRaceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "open-race.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void CommitBetweenOpenersWalScanAndIndexRead_StaysCommitted()
    {
        using SatsaviConnection writer = DbHelper.OpenFile(_path);
        writer.WalAutoCheckpoint = 0;
        Assert.Equal("wal", DbHelper.Scalar(writer, "PRAGMA journal_mode=wal"));
        DbHelper.Exec(writer, "CREATE TABLE t(x)");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(1)");

        WalHookVfs vfs = new(new DefaultVfs());
        vfs.ArmAtEndOfWalScan(() => DbHelper.Exec(writer, "INSERT INTO t VALUES(2)"));
        using SatsaviConnection opener = WalHookVfs.Open(_path, vfs);
        opener.WalAutoCheckpoint = 0;
        Assert.True(vfs.ScanHookFired);
        AssertRows("1,2", writer);
        AssertRows("1,2", opener);

        DbHelper.Exec(writer, "INSERT INTO t VALUES(3)");
        DbHelper.Exec(opener, "INSERT INTO t VALUES(4)");
        AssertRows("1,2,3,4", writer);
        AssertRows("1,2,3,4", opener);
        using SatsaviConnection check = DbHelper.OpenFile(_path);
        AssertRows("1,2,3,4", check);
        Assert.Equal("ok", DbHelper.Scalar(check, "PRAGMA integrity_check"));
    }

    private static void AssertRows(string expected, SatsaviConnection connection)
        => Assert.Equal(expected, DbHelper.Scalar(connection, "SELECT group_concat(x) FROM (SELECT x FROM t ORDER BY x)"));
}
