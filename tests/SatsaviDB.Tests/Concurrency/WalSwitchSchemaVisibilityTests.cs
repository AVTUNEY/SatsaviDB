using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalSwitchSchemaVisibilityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalSwitchSchemaVisibilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "switch.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void ConnectionOpenedBeforeWalSwitch_SeesOtherConnectionsDdlBeforeItsOwnDdl()
    {
        using (SatsaviConnection first = DbHelper.OpenFile(_path))
        using (SatsaviConnection second = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(first, "PRAGMA journal_mode=wal");
            DbHelper.Exec(first, "CREATE TABLE IF NOT EXISTS t(x)");

            DbHelper.Exec(second, "CREATE TABLE IF NOT EXISTS t(x)");
            var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(second, "CREATE TABLE t(x)"));
            Assert.Equal("table t already exists", error.Message);
            DbHelper.Exec(second, "INSERT INTO t VALUES(1)");
            Assert.Equal("1", DbHelper.Scalar(first, "SELECT count(*) FROM t"));
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM satsavi_master"));
    }

    [Fact]
    public void ConnectionOpenedBeforeWalSwitch_ReadsRowsCommittedThroughWal()
    {
        using SatsaviConnection first = DbHelper.OpenFile(_path);
        using SatsaviConnection second = DbHelper.OpenFile(_path);
        DbHelper.Exec(first, "PRAGMA journal_mode=wal");
        DbHelper.Exec(first, "CREATE TABLE t(x)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1),(2),(3)");

        Assert.Equal("3", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
    }
}
