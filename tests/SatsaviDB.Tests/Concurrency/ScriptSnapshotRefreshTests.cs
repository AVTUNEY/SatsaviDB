using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class ScriptSnapshotRefreshTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public ScriptSnapshotRefreshTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "script.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void TableDroppedBetweenScriptStatements_SecondStatementReportsMissingTable(string journalMode)
    {
        using SatsaviConnection writer = OpenWriter(journalMode);
        SharedLockHookVfs vfs = new(new DefaultVfs());
        using SatsaviConnection reader = SharedLockHookVfs.Open(_path, vfs);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        vfs.ArmOnce(() => DbHelper.Exec(writer, "DROP TABLE t"), skipSharedLocks: 1);
        SatsaviException error = Assert.Throws<SatsaviException>(
            () => DbHelper.Exec(reader, "SELECT count(*) FROM t; SELECT count(*) FROM t"));

        Assert.True(vfs.Fired);
        Assert.Equal("no such table: t", error.Message);
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void ColumnAddedBetweenScriptStatements_SecondStatementSeesNewColumn(string journalMode)
    {
        using SatsaviConnection writer = OpenWriter(journalMode);
        SharedLockHookVfs vfs = new(new DefaultVfs());
        using SatsaviConnection reader = SharedLockHookVfs.Open(_path, vfs);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        vfs.ArmOnce(() => DbHelper.Exec(writer, "ALTER TABLE t ADD COLUMN b DEFAULT 7"), skipSharedLocks: 1);
        DbHelper.Exec(reader, "SELECT count(*) FROM t; SELECT b FROM t");

        Assert.True(vfs.Fired);
        Assert.Equal(["7", "7"], DbHelper.Column(reader, "SELECT b FROM t"));
    }

    [Fact]
    public void ScriptWithOwnDdl_LaterStatementsUseCreatedTables()
    {
        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        Assert.Equal("wal", DbHelper.Scalar(connection, "PRAGMA journal_mode=wal"));

        DbHelper.Exec(connection,
            "CREATE TABLE a(x); INSERT INTO a VALUES(1); CREATE TABLE b(y); INSERT INTO b SELECT x FROM a");

        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT y FROM b"));
        using SatsaviConnection other = DbHelper.OpenFile(_path);
        Assert.Equal("1", DbHelper.Scalar(other, "SELECT y FROM b"));
    }

    private SatsaviConnection OpenWriter(string journalMode)
    {
        SatsaviConnection writer = DbHelper.OpenFile(_path);
        writer.WalAutoCheckpoint = 0;
        Assert.Equal(journalMode, DbHelper.Scalar(writer, $"PRAGMA journal_mode={journalMode}"));
        DbHelper.Exec(writer, "CREATE TABLE t(a)");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(1),(2)");
        return writer;
    }
}
