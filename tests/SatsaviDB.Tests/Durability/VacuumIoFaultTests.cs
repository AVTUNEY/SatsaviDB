using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class VacuumIoFaultTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");

    public VacuumIoFaultTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "fault.satsavi");

    public void Dispose()
    {
        SatsaviConnection.VirtualFileSystemFactory = null;
        DbHelper.DeleteDirectoryRecursive(_directory);
    }

    [Theory]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainJournal, 1)]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainJournal, 60)]
    [InlineData("delete", (int)FaultIoOperation.Sync, (int)FaultFileRole.MainJournal, 1)]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainDatabase, 1)]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainDatabase, 5)]
    [InlineData("delete", (int)FaultIoOperation.Truncate, (int)FaultFileRole.MainDatabase, 1)]
    [InlineData("delete", (int)FaultIoOperation.Sync, (int)FaultFileRole.MainDatabase, 1)]
    [InlineData("persist", (int)FaultIoOperation.Truncate, (int)FaultFileRole.MainDatabase, 1)]
    [InlineData("memory", (int)FaultIoOperation.Truncate, (int)FaultFileRole.MainDatabase, 1)]
    [InlineData("memory", (int)FaultIoOperation.Sync, (int)FaultFileRole.MainDatabase, 1)]
    [InlineData("wal", (int)FaultIoOperation.Write, (int)FaultFileRole.Wal, 1)]
    [InlineData("wal", (int)FaultIoOperation.Sync, (int)FaultFileRole.Wal, 1)]
    public void FailedVacuum_LeavesTheDatabaseAsItWas(string journalMode, int operation, int role, int occurrence)
    {
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        string expected;
        string pages;
        using (var connection = OpenSparse(journalMode))
        {
            expected = Contents(connection);
            pages = DbHelper.Scalar(connection, "PRAGMA page_count")!;

            vfs.Arm(new FaultIoRule((FaultIoOperation)operation, occurrence, (FaultFileRole)role));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "VACUUM"));
            Assert.True(vfs.FaultInjected);
            vfs.Disarm();

            Assert.Equal(expected, Contents(connection));
            Assert.Equal(pages, DbHelper.Scalar(connection, "PRAGMA page_count"));
            DbHelper.Exec(connection, "INSERT INTO t VALUES (5000, 'after the failure')");
            DbHelper.Exec(connection, "DELETE FROM t WHERE a = 5000");
            DbHelper.Exec(connection, "VACUUM");
            Assert.Equal(expected, Contents(connection));
            Assert.Equal("0", DbHelper.Scalar(connection, "PRAGMA freelist_count"));
        }

        SatsaviConnection.VirtualFileSystemFactory = null;
        using var reopened = DbHelper.OpenFile(DatabasePath);
        Assert.Equal(expected, Contents(reopened));
        Assert.InRange(int.Parse(DbHelper.Scalar(reopened, "PRAGMA page_count")!), 1, int.Parse(pages) / 2);
    }

    [Theory]
    [InlineData((int)FaultIoOperation.Truncate, 1)]
    [InlineData((int)FaultIoOperation.Sync, 1)]
    [InlineData((int)FaultIoOperation.Sync, 2)]
    [InlineData((int)FaultIoOperation.Write, 3)]
    public void FailedCheckpointAfterVacuum_KeepsTheCompactDatabaseAndCanBeRepeated(int operation, int occurrence)
    {
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        using var connection = OpenSparse("wal");
        connection.WalAutoCheckpoint = 0;
        string expected = Contents(connection);
        DbHelper.Exec(connection, "VACUUM");

        vfs.Arm(new FaultIoRule((FaultIoOperation)operation, occurrence, FaultFileRole.MainDatabase));
        try { connection.Checkpoint(SatsaviCheckpointMode.Truncate); }
        catch (SatsaviException) { }
        Assert.True(vfs.FaultInjected);
        vfs.Disarm();

        Assert.Equal(expected, Contents(connection));
        connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        Assert.Equal(expected, Contents(connection));
        Assert.Equal(long.Parse(DbHelper.Scalar(connection, "PRAGMA page_count")!) * 4096,
            new FileInfo(DatabasePath).Length);
    }

    private SatsaviConnection OpenSparse(string journalMode)
    {
        var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(connection, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)");
        DbHelper.Exec(connection, "CREATE INDEX t_b ON t(b)");
        DbHelper.Exec(connection,
            $"INSERT INTO t SELECT x, printf('%0*d', 100 + (x % 9) * 900, x) FROM ({VacuumCompactionTests.Numbers(200)})");
        DbHelper.Exec(connection, "DELETE FROM t WHERE a % 5 <> 0");
        connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        return connection;
    }

    private static string Contents(SatsaviConnection connection)
        => string.Join("\n", DbHelper.Column(connection, "SELECT a || ':' || b FROM t ORDER BY a")) + "\n" +
            string.Join("\n", DbHelper.Column(connection, "SELECT a FROM t INDEXED BY t_b WHERE b > '0' ORDER BY b")) + "\n" +
            DbHelper.Scalar(connection, "PRAGMA integrity_check");
}
