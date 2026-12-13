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
        vfs.ArmOnce(() => DbHelper.Exec(writer, "CREATE TABLE u(v)"));
        using SatsaviConnection reader = SharedLockHookVfs.Open(_path, vfs);

        Assert.True(vfs.Fired);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
        Assert.Equal("0", DbHelper.Scalar(reader, "SELECT count(*) FROM u"));
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    [Fact]
    public void TablesMovedBeforeAnyWalReadOfOpen_OpenReadsOneConsistentSchema()
    {
        int commits = 0;
        for (int readsToSkip = 0; ; readsToSkip++)
        {
            string path = Path.Combine(_tempDir, $"moved{readsToSkip}.satsavi");
            using SatsaviConnection writer = DbHelper.OpenFile(path);
            writer.WalAutoCheckpoint = 0;
            DbHelper.Exec(writer, "PRAGMA journal_mode=wal");
            DbHelper.Exec(writer, "CREATE TABLE first(a UNIQUE, b)");
            for (int i = 0; i < 4; i++)
                DbHelper.Exec(writer, $"CREATE TABLE gone{i}(a)");
            DbHelper.Exec(writer, "CREATE TABLE t(a UNIQUE, b)");
            DbHelper.Exec(writer, "INSERT INTO first VALUES (9, NULL)");
            DbHelper.Exec(writer, "INSERT INTO t VALUES (1, 'one'), (2, 'two')");

            WalHookVfs vfs = new(new DefaultVfs());
            vfs.ArmBeforeWalRead(() =>
            {
                for (int i = 0; i < 4; i++)
                    DbHelper.Exec(writer, $"DROP TABLE gone{i}");
                DbHelper.Exec(writer, "VACUUM");
                DbHelper.Exec(writer, "INSERT INTO first VALUES (10, printf('%050000d', 1))");
                commits++;
            }, readsToSkip);
            using SatsaviConnection reader = WalHookVfs.Open(path, vfs);
            if (!vfs.ReadHookFired)
                break;

            Assert.Equal(["one", "two"], DbHelper.Column(reader, "SELECT b FROM t WHERE a > 0 ORDER BY a"));
            Assert.Equal(["first", "t"], DbHelper.Column(reader, "SELECT name FROM satsavi_master WHERE type = 'table' ORDER BY name"));
            Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reader, "INSERT INTO t VALUES (2, 'again')"));
        }

        Assert.True(commits > 10, $"only {commits} read positions were covered");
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
