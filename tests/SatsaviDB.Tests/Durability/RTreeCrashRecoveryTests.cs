using SatsaviDB;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class RTreeCrashRecoveryTests : IDisposable
{
    private const int RowCount = 600;
    private const string AllRows = "SELECT count(*), min(id), max(id), total(x0), total(x1) FROM r";
    private const string InsertMany =
        "WITH RECURSIVE n(i) AS (SELECT {0} UNION ALL SELECT i + 1 FROM n WHERE i < {1}) " +
        "INSERT INTO r SELECT i, i, i + 0.5 FROM n";
    private readonly string _tempDir;
    private readonly string _path;

    public RTreeCrashRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "crash.satsavi");
    }

    public void Dispose()
    {
        PagerCrashInjection.Clear();
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Theory]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalHeaderWrite, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalRecordWrite, 2, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalSync, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabasePageWrite, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabasePageWrite, 3, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabaseSync, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.BeforeJournalDelete, 1, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalDelete, 1, true)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameHeaderWrite, 1, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameDataWrite, 2, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalSync, 1, true)]
    public void CrashDuringCommit_KeepsCommittedRowsAndDropsUncommittedRows(
        string journalMode, int crashPointValue, int hit, bool committed)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        string after;
        using (SatsaviConnection reference = DbHelper.OpenTemporaryFile())
        {
            Populate(reference);
            ChangeRows(reference);
            after = Summary(reference);
        }

        SatsaviConnection connection = CreatePopulated(journalMode);
        string before = Summary(connection);
        Assert.NotEqual(before, after);

        int hits = 0;
        PagerCrashInjection.Configure(point => point == crashPoint && ++hits == hit);
        CrashAndClose(connection, crashPoint, () =>
        {
            DbHelper.Exec(connection, "BEGIN");
            ChangeRows(connection);
            DbHelper.Exec(connection, "COMMIT");
        });

        AssertRecovered(committed ? after : before);
    }

    [Theory]
    [InlineData("delete", (int)PagerCrashPoint.AfterDatabasePageWrite, false)]
    [InlineData("delete", (int)PagerCrashPoint.AfterJournalDelete, true)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalFrameDataWrite, false)]
    [InlineData("wal", (int)PagerCrashPoint.AfterWalSync, true)]
    public void CrashDuringCreate_LeavesBothOrNeitherCatalogRow(string journalMode, int crashPointValue, bool committed)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
        DbHelper.Exec(connection, "CREATE TABLE seed(a)");
        int hits = 0;
        PagerCrashInjection.Configure(point => point == crashPoint && ++hits == 1);
        CrashAndClose(connection, crashPoint,
            () => DbHelper.Exec(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)"));

        using SatsaviConnection recovered = OpenVerified();
        Assert.Equal(committed ? "2" : "0",
            DbHelper.Scalar(recovered, "SELECT count(*) FROM satsavi_master WHERE name IN ('r', 'r_rowid')"));
        DbHelper.Exec(recovered, "CREATE VIRTUAL TABLE IF NOT EXISTS r USING rtree(id, x0, x1)");
        DbHelper.Exec(recovered, "INSERT INTO r VALUES (1, 2, 3)");
        Assert.Equal("1", DbHelper.Scalar(recovered, "SELECT count(*) FROM r"));
        Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("wal")]
    public void CrashWithAnOpenTransaction_DropsItsRows(string journalMode)
    {
        SatsaviConnection connection = CreatePopulated(journalMode);
        string before = Summary(connection);
        DbHelper.Exec(connection, "PRAGMA cache_size=4");
        DbHelper.Exec(connection, "BEGIN");
        ChangeRows(connection);
        connection.SimulateCrashCloseForTests();
        DisposeCrashed(connection);

        AssertRecovered(before);
    }

    [Theory]
    [InlineData("delete", (int)FaultIoOperation.Sync)]
    [InlineData("wal", (int)FaultIoOperation.Sync)]
    [InlineData("delete", (int)FaultIoOperation.Write)]
    [InlineData("wal", (int)FaultIoOperation.Write)]
    public void FailedCommit_RestoresRowsInTheSameConnectionAndOnDisk(string journalMode, int operationValue)
    {
        var operation = (FaultIoOperation)operationValue;
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 63, journalMode: journalMode, durabilityMode: "FULL");
        Func<string, IVirtualFileSystem>? previous = SatsaviConnection.VirtualFileSystemFactory;
        SatsaviConnection.VirtualFileSystemFactory = path => path.StartsWith(_tempDir, StringComparison.Ordinal)
            ? vfs
            : previous?.Invoke(path) ?? new DefaultVfs();
        string before;
        try
        {
            using SatsaviConnection connection = CreatePopulated(journalMode);
            before = Summary(connection);
            vfs.Arm(new FaultIoRule(operation, ResultCode: ResultCode.IoErr));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "UPDATE r SET x1 = x1 + 1000"));
            Assert.True(vfs.FaultInjected);
            vfs.Disarm();
            if (!connection.IsPoisoned)
                Assert.Equal(before, Summary(connection));
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = previous;
        }

        AssertRecovered(before);
    }

    private SatsaviConnection CreatePopulated(string journalMode)
    {
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, $"PRAGMA journal_mode={journalMode}");
        Populate(connection);
        return connection;
    }

    private static void Populate(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, "CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)");
        DbHelper.Exec(connection, InsertRows(1, RowCount));
    }

    private static void ChangeRows(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, InsertRows(RowCount + 1, RowCount * 2));
        DbHelper.Exec(connection, "UPDATE r SET x1 = x1 + 10 WHERE id <= 100");
        DbHelper.Exec(connection, "DELETE FROM r WHERE id BETWEEN 200 AND 250");
    }

    private static string InsertRows(int first, int last)
        => string.Format(System.Globalization.CultureInfo.InvariantCulture, InsertMany, first, last);

    private static string Summary(SatsaviConnection connection)
        => string.Join('|', DbHelper.Query(connection, AllRows).Single());

    private static void CrashAndClose(SatsaviConnection connection, PagerCrashPoint crashPoint, Action work)
    {
        var crash = Assert.Throws<PagerCrashInjectionException>(work);
        Assert.Equal(crashPoint, crash.Point);
        PagerCrashInjection.Clear();
        connection.SimulateCrashCloseForTests();
        DisposeCrashed(connection);
    }

    private static void DisposeCrashed(SatsaviConnection connection)
    {
        try
        {
            connection.Dispose();
        }
        catch (Exception exception) when (exception is SatsaviException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private SatsaviConnection OpenVerified()
    {
        var connection = new SatsaviConnection(_path) { VerifyIntegrityOnOpen = true };
        connection.Open();
        return connection;
    }

    private void AssertRecovered(string expected)
    {
        using (SatsaviConnection recovered = OpenVerified())
        {
            Assert.Equal(expected, Summary(recovered));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
            DbHelper.Exec(recovered, "INSERT INTO r VALUES (90000, 1, 2)");
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM r WHERE id = 90000"));
        DbHelper.Exec(reopened, "DELETE FROM r WHERE id = 90000");
        Assert.Equal(expected, Summary(reopened));
    }
}
