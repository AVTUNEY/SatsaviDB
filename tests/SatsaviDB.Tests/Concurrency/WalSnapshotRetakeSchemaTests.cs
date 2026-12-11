using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class WalSnapshotRetakeSchemaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalSnapshotRetakeSchemaTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "retake.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void DdlCommittedBetweenSnapshotRefreshAndReaderRegistration_PreparedReaderUsesNewSchema()
    {
        using SatsaviConnection writer = OpenWalWriter();
        using SatsaviConnection reader = OpenHookedReader(out SharedLockHookVfs vfs);
        using SatsaviCommand select = reader.CreateCommand();
        select.CommandText = "SELECT * FROM t ORDER BY a";
        select.Prepare();
        Assert.Equal(["1", "2"], ReadRows(select));

        vfs.ArmOnce(() => DbHelper.Exec(writer, "ALTER TABLE t ADD COLUMN b DEFAULT 7"));
        List<string> rows = ReadRows(select);

        Assert.True(vfs.Fired);
        Assert.Equal(["1|7", "2|7"], rows);
    }

    [Fact]
    public void TableDroppedBetweenSnapshotRefreshAndReaderRegistration_ReaderReportsMissingTable()
    {
        using SatsaviConnection writer = OpenWalWriter();
        using SatsaviConnection reader = OpenHookedReader(out SharedLockHookVfs vfs);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        vfs.ArmOnce(() => DbHelper.Exec(writer, "DROP TABLE t"));
        SatsaviException error = Assert.Throws<SatsaviException>(
            () => DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        Assert.True(vfs.Fired);
        Assert.Equal("no such table: t", error.Message);
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    [Fact]
    public void TableRecreatedBetweenSnapshotRefreshAndReaderRegistration_ReaderSeesNewTable()
    {
        using SatsaviConnection writer = OpenWalWriter();
        using SatsaviConnection reader = OpenHookedReader(out SharedLockHookVfs vfs);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        vfs.ArmOnce(() =>
        {
            DbHelper.Exec(writer, "DROP TABLE t");
            DbHelper.Exec(writer, "CREATE TABLE t(x, y, a)");
            DbHelper.Exec(writer, "INSERT INTO t VALUES('x', 'y', 10)");
        });
        List<string[]> rows = DbHelper.Query(reader, "SELECT * FROM t");

        Assert.True(vfs.Fired);
        string[] row = Assert.Single(rows);
        Assert.Equal(["x", "y", "10"], row);
    }

    [Fact]
    public void DdlCommittedWhileOpenLoadsSchema_OpenLoadsEachTableOnce()
    {
        using SatsaviConnection writer = OpenWalWriter();
        SharedLockHookVfs vfs = new(new DefaultVfs());
        vfs.ArmOnce(() => DbHelper.Exec(writer, "CREATE TABLE u(v)"), skipSharedLocks: 1);
        using SatsaviConnection reader = SharedLockHookVfs.Open(_path, vfs);

        Assert.True(vfs.Fired);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
        Assert.Equal("0", DbHelper.Scalar(reader, "SELECT count(*) FROM u"));
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    private SatsaviConnection OpenWalWriter()
    {
        SatsaviConnection writer = DbHelper.OpenFile(_path);
        writer.WalAutoCheckpoint = 0;
        Assert.Equal("wal", DbHelper.Scalar(writer, "PRAGMA journal_mode=wal"));
        DbHelper.Exec(writer, "CREATE TABLE t(a)");
        DbHelper.Exec(writer, "INSERT INTO t VALUES(1),(2)");
        return writer;
    }

    private SatsaviConnection OpenHookedReader(out SharedLockHookVfs vfs)
    {
        SharedLockHookVfs hook = new(new DefaultVfs());
        vfs = hook;
        SatsaviConnection.VirtualFileSystemFactory = _ => hook;
        try
        {
            SatsaviConnection reader = DbHelper.OpenFile(_path);
            reader.WalAutoCheckpoint = 0;
            return reader;
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
        }
    }

    private static List<string> ReadRows(SatsaviCommand command)
    {
        List<string> rows = [];
        using SatsaviDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            string[] values = new string[reader.FieldCount];
            for (int i = 0; i < values.Length; i++)
                values[i] = reader.GetValue(i)?.ToString() ?? "null";
            rows.Add(string.Join('|', values));
        }

        return rows;
    }
}
