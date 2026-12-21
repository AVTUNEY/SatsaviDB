using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class VacuumCrashRecoveryTests : IDisposable
{
    private const int PageSize = 4096;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");

    public VacuumCrashRecoveryTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "crash.satsavi");

    public void Dispose()
    {
        PagerCrashInjection.Clear();
        DbHelper.DeleteDirectoryRecursive(_directory);
    }

    public static TheoryData<string, int, int, bool?> CrashPoints()
    {
        var cases = new TheoryData<string, int, int, bool?>();
        void Add(string mode, PagerCrashPoint point, int[] hits, bool? compacted)
        {
            foreach (int hit in hits)
                cases.Add(mode, (int)point, hit, compacted);
        }

        foreach (string mode in new[] { "delete", "truncate", "persist" })
        {
            Add(mode, PagerCrashPoint.AfterJournalHeaderWrite, [1], false);
            Add(mode, PagerCrashPoint.AfterJournalRecordWrite, [1, 10, 200], false);
            Add(mode, PagerCrashPoint.AfterJournalSync, [1], false);
            Add(mode, PagerCrashPoint.AfterDatabasePageWrite, [1, 10], false);
            Add(mode, PagerCrashPoint.AfterDatabaseTruncate, [1], false);
            Add(mode, PagerCrashPoint.AfterDatabaseSync, [1], false);
        }

        Add("delete", PagerCrashPoint.BeforeJournalDelete, [1], false);
        Add("delete", PagerCrashPoint.AfterJournalDelete, [1], true);
        Add("wal", PagerCrashPoint.AfterWalFrameHeaderWrite, [1, 10], false);
        Add("wal", PagerCrashPoint.AfterWalFrameDataWrite, [1, 10], false);
        Add("wal", PagerCrashPoint.AfterWalSync, [1], true);
        Add("wal", PagerCrashPoint.AfterWalIndexStagedHeaderWrite, [1], null);
        Add("wal", PagerCrashPoint.AfterWalIndexPublishedHeaderWrite, [1], null);
        return cases;
    }

    [Theory]
    [MemberData(nameof(CrashPoints))]
    public void CrashDuringVacuum_KeepsEveryRowAndAConsistentFileSize(
        string journalMode, int crashPointValue, int hit, bool? compacted)
    {
        long sizeBefore = CreateSparseDatabase(journalMode, out string expected);
        CrashDuring((PagerCrashPoint)crashPointValue, hit, connection => DbHelper.Exec(connection, "VACUUM"));

        using (var recovered = OpenVerified())
        {
            Assert.Equal(expected, Contents(recovered));
            string freePages = DbHelper.Scalar(recovered, "PRAGMA freelist_count")!;
            if (compacted != null)
                Assert.Equal(compacted.Value, freePages == "0");
            recovered.Checkpoint(SatsaviCheckpointMode.Truncate);
            AssertFileMatchesPageCount(recovered);
            if (freePages != "0")
                Assert.Equal(sizeBefore, new FileInfo(DatabasePath).Length);
            DbHelper.Exec(recovered, "VACUUM");
            Assert.Equal(expected, Contents(recovered));
            recovered.Checkpoint(SatsaviCheckpointMode.Truncate);
            AssertFileMatchesPageCount(recovered);
        }

        Assert.InRange(new FileInfo(DatabasePath).Length, 1, sizeBefore / 2);
    }

    [Theory]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointPageWrite, 1)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointPageWrite, 8)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointDbSync, 1)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointTruncate, 1)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointHeaderWrite, 1)]
    public void CrashDuringTheCheckpointAfterVacuum_KeepsTheCompactDatabase(int crashPointValue, int hit)
    {
        long sizeBefore = CreateSparseDatabase("wal", out string expected);
        using (var connection = DbHelper.OpenFile(DatabasePath))
        {
            connection.WalAutoCheckpoint = 0;
            DbHelper.Exec(connection, "VACUUM");
            DbHelper.Exec(connection, "INSERT INTO t VALUES (90001, 'after vacuum')");
            expected = Contents(connection);
        }

        CrashDuring((PagerCrashPoint)crashPointValue, hit,
            connection => connection.Checkpoint(SatsaviCheckpointMode.Truncate));

        using var recovered = OpenVerified();
        Assert.Equal(expected, Contents(recovered));
        Assert.Equal("0", DbHelper.Scalar(recovered, "PRAGMA freelist_count"));
        recovered.Checkpoint(SatsaviCheckpointMode.Truncate);
        AssertFileMatchesPageCount(recovered);
        Assert.InRange(new FileInfo(DatabasePath).Length, 1, sizeBefore / 2);
        Assert.Equal(expected, Contents(recovered));
    }

    private long CreateSparseDatabase(string journalMode, out string expected)
    {
        using var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(connection, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)");
        DbHelper.Exec(connection, "CREATE INDEX t_b ON t(b)");
        DbHelper.Exec(connection,
            $"INSERT INTO t SELECT x, printf('%0*d', 100 + (x % 40) * 200, x) FROM ({VacuumCompactionTests.Numbers(400)})");
        DbHelper.Exec(connection, "DELETE FROM t WHERE a % 5 <> 0");
        connection.Checkpoint(SatsaviCheckpointMode.Truncate);
        expected = Contents(connection);
        return new FileInfo(DatabasePath).Length;
    }

    private void CrashDuring(PagerCrashPoint crashPoint, int hit, Action<SatsaviConnection> action)
    {
        SatsaviConnection connection = DbHelper.OpenFile(DatabasePath);
        try
        {
            Assert.Equal("80", DbHelper.Scalar(connection, "SELECT count(*) FROM t WHERE a < 90000"));
            int hits = 0;
            PagerCrashInjection.Configure(point => point == crashPoint && ++hits == hit);
            Assert.Equal(crashPoint, Assert.Throws<PagerCrashInjectionException>(() => action(connection)).Point);
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();
        }
        finally
        {
            PagerCrashInjection.Clear();
            try { connection.Dispose(); }
            catch (Exception exception) when (exception is SatsaviException or InvalidOperationException or ObjectDisposedException)
            {
            }
            ForgetReadersOfTheCrashedProcess();
        }
    }

    private void ForgetReadersOfTheCrashedProcess() => File.Delete(DatabasePath + "-shm");

    private SatsaviConnection OpenVerified()
    {
        var connection = new SatsaviConnection(DatabasePath) { VerifyIntegrityOnOpen = true };
        connection.Open();
        return connection;
    }

    private void AssertFileMatchesPageCount(SatsaviConnection connection)
        => Assert.Equal(long.Parse(DbHelper.Scalar(connection, "PRAGMA page_count")!) * PageSize,
            new FileInfo(DatabasePath).Length);

    private static string Contents(SatsaviConnection connection)
        => string.Join("\n", DbHelper.Column(connection, "SELECT a || ':' || b FROM t ORDER BY a")) + "\n" +
            string.Join("\n", DbHelper.Column(connection, "SELECT a FROM t INDEXED BY t_b WHERE b > '0' ORDER BY b")) + "\n" +
            DbHelper.Scalar(connection, "PRAGMA integrity_check");
}
