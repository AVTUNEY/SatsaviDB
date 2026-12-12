using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class GroupCommitFailureTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public GroupCommitFailureTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "group-failure.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public async Task FailedBatchSync_FailsEveryParticipant_AndLaterCommitsSurviveRecovery()
    {
        using (SatsaviConnection setup = DbHelper.OpenFile(_path))
        {
            Assert.Equal("wal", DbHelper.Scalar(setup, "PRAGMA journal_mode=wal"));
            DbHelper.Exec(setup, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
            DbHelper.Exec(setup, "INSERT INTO t VALUES(0, 'base')");
        }

        WalHookVfs vfs = new(new DefaultVfs());
        using SatsaviConnection first = OpenWriter(vfs);
        using SatsaviConnection second = OpenWriter(vfs);
        bool secondQueued = false;
        vfs.ArmBeforeFirstFrameWrite(() => secondQueued = SpinWait.SpinUntil(
            () => first.GetStorageMetrics().WaitingWriters >= 1, TimeSpan.FromSeconds(30)));
        vfs.FailNextWalSyncs(1);

        Task<Exception?> firstInsert = Insert(first, 1);
        Task<Exception?> secondInsert = Insert(second, 2);
        Exception?[] failures = await Task.WhenAll(firstInsert, secondInsert);

        Assert.True(secondQueued);
        Assert.All(failures, failure => Assert.IsType<SatsaviException>(failure));
        AssertRows("0", first);
        AssertRows("0", second);

        DbHelper.Exec(second, "INSERT INTO t VALUES(20, 'retry')");
        DbHelper.Exec(first, "INSERT INTO t VALUES(10, 'retry')");
        DbHelper.Exec(second, "INSERT INTO t VALUES(21, 'retry')");
        AssertRows("0,10,20,21", first);
        AssertRows("0,10,20,21", second);

        first.SimulateCrashCloseForTests();
        second.SimulateCrashCloseForTests();
        using SatsaviConnection recovered = DbHelper.OpenFile(_path);
        AssertRows("0,10,20,21", recovered);
        Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
    }

    private SatsaviConnection OpenWriter(WalHookVfs vfs)
    {
        SatsaviConnection connection = WalHookVfs.Open(_path, vfs, busyTimeout: 30_000);
        connection.Synchronous = 2;
        connection.WalAutoCheckpoint = 0;
        return connection;
    }

    private static Task<Exception?> Insert(SatsaviConnection connection, int id)
        => Task.Factory.StartNew(() =>
        {
            try
            {
                DbHelper.Exec(connection, $"INSERT INTO t VALUES({id}, 'batched')");
                return null;
            }
            catch (Exception exception)
            {
                return exception;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void AssertRows(string expected, SatsaviConnection connection)
        => Assert.Equal(expected, DbHelper.Scalar(connection, "SELECT group_concat(id) FROM (SELECT id FROM t ORDER BY id)"));
}
