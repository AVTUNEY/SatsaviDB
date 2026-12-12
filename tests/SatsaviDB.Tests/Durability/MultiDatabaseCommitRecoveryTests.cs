using SatsaviDB.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class MultiDatabaseCommitRecoveryTests : IDisposable
{
    private readonly string _directory;
    private readonly string _mainPath;
    private readonly string _auxPath;

    public MultiDatabaseCommitRecoveryTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_MultiCommit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _mainPath = Path.Combine(_directory, "main.db");
        _auxPath = Path.Combine(_directory, "aux.db");
    }

    public void Dispose()
    {
        PagerCrashInjection.Clear();
        SatsaviConnection.VirtualFileSystemFactory = null;
        DbHelper.DeleteDirectoryRecursive(_directory);
    }

    [Theory]
    [InlineData((int)PagerCrashPoint.AfterSuperJournalSync, 1, false)]
    [InlineData((int)PagerCrashPoint.AfterSuperJournalTrailerWrite, 1, false)]
    [InlineData((int)PagerCrashPoint.AfterSuperJournalTrailerWrite, 2, false)]
    [InlineData((int)PagerCrashPoint.AfterJournalSync, 1, false)]
    [InlineData((int)PagerCrashPoint.AfterJournalSync, 2, false)]
    [InlineData((int)PagerCrashPoint.AfterDatabasePageWrite, 1, false)]
    [InlineData((int)PagerCrashPoint.AfterDatabaseSync, 1, false)]
    [InlineData((int)PagerCrashPoint.AfterDatabasePageWrite, 3, false)]
    [InlineData((int)PagerCrashPoint.AfterDatabaseSync, 2, false)]
    [InlineData((int)PagerCrashPoint.AfterSuperJournalDelete, 1, true)]
    [InlineData((int)PagerCrashPoint.BeforeJournalDelete, 1, true)]
    [InlineData((int)PagerCrashPoint.AfterJournalDelete, 1, true)]
    [InlineData((int)PagerCrashPoint.BeforeJournalDelete, 2, true)]
    public void CrashDuringTwoFileCommit_RecoversBothFilesToTheSameTransaction(
        int pointValue, int occurrence, bool committed)
    {
        var point = (PagerCrashPoint)pointValue;
        SatsaviConnection connection = OpenWithBaseline();
        int hits = 0;
        PagerCrashInjection.Configure(candidate => candidate == point && ++hits == occurrence);
        try
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO m VALUES ('new')");
            DbHelper.Exec(connection, "INSERT INTO aux.a VALUES ('new')");
            var crash = Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(connection, "COMMIT"));
            Assert.Equal(point, crash.Point);
        }
        finally
        {
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
        }

        AssertRecoveredState(committed, openAuxFirst: false);
        AssertRecoveredState(committed, openAuxFirst: true);
        Assert.Empty(Directory.GetFiles(_directory, "*-journal"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CrashAfterBothFilesWereWritten_RecoversWhicheverFileIsOpenedFirst(bool openAuxFirst)
    {
        SatsaviConnection connection = OpenWithBaseline();
        int hits = 0;
        PagerCrashInjection.Configure(candidate => candidate == PagerCrashPoint.AfterDatabaseSync && ++hits == 2);
        try
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO m VALUES ('new')");
            DbHelper.Exec(connection, "INSERT INTO aux.a VALUES ('new')");
            Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(connection, "COMMIT"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
        }

        AssertRecoveredState(committed: false, openAuxFirst);
        Assert.Empty(Directory.GetFiles(_directory, "*-mj*"));
    }

    [Theory]
    [InlineData((int)FaultIoOperation.Sync, (int)FaultFileRole.SuperJournal, 1)]
    [InlineData((int)FaultIoOperation.Write, (int)FaultFileRole.SuperJournal, 1)]
    [InlineData((int)FaultIoOperation.Sync, (int)FaultFileRole.MainJournal, 2)]
    [InlineData((int)FaultIoOperation.Sync, (int)FaultFileRole.MainDatabase, 2)]
    [InlineData((int)FaultIoOperation.Delete, (int)FaultFileRole.SuperJournal, 1)]
    public void IoFailureBeforeCommitPoint_RollsBackBothFilesAndKeepsConnectionUsable(
        int operationValue, int roleValue, int occurrence)
    {
        var operation = (FaultIoOperation)operationValue;
        var role = (FaultFileRole)roleValue;
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        using (SatsaviConnection connection = OpenWithBaseline())
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO m VALUES ('new')");
            DbHelper.Exec(connection, "INSERT INTO aux.a VALUES ('new')");
            vfs.Arm(new FaultIoRule(operation, occurrence, role));
            var failure = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "COMMIT"));
            vfs.Disarm();
            Assert.True(vfs.FaultInjected);
            Assert.Equal(ResultCode.IoErr, failure.ResultCode);
            Assert.False(connection.InExplicitTransaction);
            Assert.False(connection.IsPoisoned);
            Assert.Equal("base", DbHelper.Scalar(connection, "SELECT group_concat(v) FROM m"));
            Assert.Equal("base", DbHelper.Scalar(connection, "SELECT group_concat(v) FROM aux.a"));
            DbHelper.Exec(connection, "INSERT INTO aux.a VALUES ('after')");
        }
        SatsaviConnection.VirtualFileSystemFactory = null;

        using var main = DbHelper.OpenFile(_mainPath);
        Assert.Equal("base", DbHelper.Scalar(main, "SELECT group_concat(v) FROM m"));
        using var aux = DbHelper.OpenFile(_auxPath);
        Assert.Equal("base,after", DbHelper.Scalar(aux, "SELECT group_concat(v) FROM a"));
        Assert.Empty(Directory.GetFiles(_directory, "*-journal"));
        Assert.Empty(Directory.GetFiles(_directory, "*-mj*"));
    }

    [Fact]
    public void WalAttachedDatabase_CommitsWithoutSuperJournal()
    {
        using (SatsaviConnection connection = OpenWithBaseline())
        {
            DbHelper.Exec(connection, "DETACH DATABASE aux");
            using (var aux = DbHelper.OpenFile(_auxPath))
                DbHelper.Exec(aux, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, $"ATTACH DATABASE '{_auxPath}' AS aux");
            bool superJournalCreated = false;
            PagerCrashInjection.Configure(point =>
            {
                superJournalCreated |= point == PagerCrashPoint.AfterSuperJournalSync;
                return false;
            });
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO m VALUES ('new')");
            DbHelper.Exec(connection, "INSERT INTO aux.a VALUES ('new')");
            DbHelper.Exec(connection, "COMMIT");
            PagerCrashInjection.Clear();
            Assert.False(superJournalCreated);
        }

        AssertRecoveredState(committed: true, openAuxFirst: false);
    }

    private SatsaviConnection OpenWithBaseline()
    {
        var connection = new SatsaviConnection(_mainPath);
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE m(v)");
        DbHelper.Exec(connection, "INSERT INTO m VALUES ('base')");
        DbHelper.Exec(connection, $"ATTACH DATABASE '{_auxPath}' AS aux");
        DbHelper.Exec(connection, "CREATE TABLE aux.a(v)");
        DbHelper.Exec(connection, "INSERT INTO aux.a VALUES ('base')");
        return connection;
    }

    private void AssertRecoveredState(bool committed, bool openAuxFirst)
    {
        string expected = committed ? "base,new" : "base";
        if (openAuxFirst)
        {
            using var aux = DbHelper.OpenFile(_auxPath);
            Assert.Equal(expected, DbHelper.Scalar(aux, "SELECT group_concat(v) FROM a"));
            Assert.Equal("ok", DbHelper.Scalar(aux, "PRAGMA integrity_check"));
        }
        using var main = DbHelper.OpenFile(_mainPath);
        Assert.Equal(expected, DbHelper.Scalar(main, "SELECT group_concat(v) FROM m"));
        Assert.Equal("ok", DbHelper.Scalar(main, "PRAGMA integrity_check"));
        DbHelper.Exec(main, $"ATTACH DATABASE '{_auxPath}' AS aux");
        Assert.Equal(expected, DbHelper.Scalar(main, "SELECT group_concat(v) FROM aux.a"));
    }
}
