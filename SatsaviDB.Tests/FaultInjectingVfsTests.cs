using SatsaviDB;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class FaultInjectingVfsTests
{
    public static IEnumerable<object[]> DirectOperations =>
        Enum.GetValues<FaultIoOperation>()
            .Where(static operation => operation != FaultIoOperation.ShmBarrier)
            .Select(static operation => new object[] { (int)operation });

    [Theory]
    [MemberData(nameof(DirectOperations))]
    public void EveryPersistentVfsOperation_CanFailAtExactOccurrence(
        int operationValue)
    {
        var operation = (FaultIoOperation)operationValue;
        string directory = NewDirectory();
        string path = Path.Combine(directory, "direct.bin");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 771,
            journalMode: "rollback", durabilityMode: "FULL");
        IVirtualFile? file = null;
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
                out file, out _));
            Assert.NotNull(file);
            Assert.Equal(ResultCode.OK, file!.Write(new byte[64], 64, 0));
            vfs.ClearLog();
            vfs.Arm(new FaultIoRule(operation, ResultCode: ResultCode.IoErr));

            var rc = Invoke(operation, vfs, file, path);

            Assert.Equal(ResultCode.IoErr, rc);
            Assert.True(vfs.FaultInjected);
            var injected = Assert.Single(vfs.Events, static e => e.Injected);
            Assert.Equal(operation, injected.Operation);
            Assert.Equal(771, injected.Seed);
            Assert.Equal("rollback", injected.JournalMode);
            Assert.Equal("FULL", injected.DurabilityMode);
            Assert.True(injected.Sequence > 0);
        }
        finally
        {
            file?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void SharedMemoryBarrier_CanFailAndIsLogged()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "barrier.bin");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 773);
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
                out var file, out _));
            using (file)
            {
                vfs.Arm(new FaultIoRule(FaultIoOperation.ShmBarrier));
                Assert.Throws<SatsaviException>(() => file!.ShmBarrier());
            }
            var injected = Assert.Single(vfs.Events, static e => e.Injected);
            Assert.Equal(FaultIoOperation.ShmBarrier, injected.Operation);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void NthMatchingOperation_LeavesEarlierOperationsUntouched()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "nth.bin");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 19);
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
                out var file, out _));
            using (file)
            {
                vfs.ClearLog();
                vfs.Arm(new FaultIoRule(FaultIoOperation.Write,
                    Occurrence: 3, FileRole: FaultFileRole.MainDatabase,
                    ResultCode: ResultCode.Full));
                Assert.Equal(ResultCode.OK, file!.Write(new byte[8], 8, 0));
                Assert.Equal(ResultCode.OK, file.Write(new byte[8], 8, 8));
                Assert.Equal(ResultCode.Full, file.Write(new byte[8], 8, 16));
            }

            var writes = vfs.Events.Where(static e => e.Operation == FaultIoOperation.Write).ToArray();
            Assert.Equal(3, writes.Length);
            Assert.False(writes[0].Injected);
            Assert.False(writes[1].Injected);
            Assert.True(writes[2].Injected);
            Assert.Equal(0, writes[2].ActualBytes);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Theory]
    [InlineData((int)FaultIoEffect.ShortWrite)]
    [InlineData((int)FaultIoEffect.TornWrite)]
    public void PartialWriteEffects_PersistOnlyReportedFragments(int effectValue)
    {
        var effect = (FaultIoEffect)effectValue;
        string directory = NewDirectory();
        string path = Path.Combine(directory, "partial.bin");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 23);
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
                out var file, out _));
            using (file)
            {
                byte[] payload = Enumerable.Range(1, 64).Select(static i => (byte)i).ToArray();
                vfs.Arm(new FaultIoRule(FaultIoOperation.Write,
                    FileRole: FaultFileRole.MainDatabase, Effect: effect,
                    ResultCode: ResultCode.IoErr, PartialBytes: 8));
                Assert.Equal(ResultCode.IoErr, file!.Write(payload, payload.Length, 0));
            }

            var injected = Assert.Single(vfs.Events, static e => e.Injected);
            Assert.Equal(effect == FaultIoEffect.TornWrite ? 16 : 8,
                injected.ActualBytes);
            Assert.Equal(effect == FaultIoEffect.TornWrite ? 64 : 8,
                new FileInfo(path).Length);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void ShortRead_ClearsUnreadTailAndReportsExtendedIoError()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "short-read.bin");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 29);
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
                out var file, out _));
            using (file)
            {
                Assert.Equal(ResultCode.OK, file!.Write(Enumerable.Repeat((byte)0x5a, 32).ToArray(), 32, 0));
                vfs.Arm(new FaultIoRule(FaultIoOperation.Read,
                    FileRole: FaultFileRole.MainDatabase,
                    Effect: FaultIoEffect.ShortRead, PartialBytes: 7));
                byte[] buffer = Enumerable.Repeat((byte)0xff, 32).ToArray();
                Assert.Equal((ResultCode)ExtendedResultCode.IoErrShortRead,
                    file.Read(buffer, buffer.Length, 0));
                Assert.All(buffer.AsSpan(0, 7).ToArray(), static value => Assert.Equal(0x5a, value));
                Assert.All(buffer.AsSpan(7).ToArray(), static value => Assert.Equal(0, value));
            }
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void GrowthOnlyRule_AllowsOverwriteAndRejectsExtension()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "growth.bin");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 31);
        try
        {
            Assert.Equal(ResultCode.OK, vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
                out var file, out _));
            using (file)
            {
                Assert.Equal(ResultCode.OK, file!.Write(new byte[32], 32, 0));
                vfs.Arm(new FaultIoRule(FaultIoOperation.Write,
                    FileRole: FaultFileRole.MainDatabase,
                    ResultCode: ResultCode.Full, OnlyWhenGrowing: true));
                Assert.Equal(ResultCode.OK, file.Write(new byte[8], 8, 0));
                Assert.Equal(ResultCode.Full, file.Write(new byte[8], 8, 32));
            }

            var injected = Assert.Single(vfs.Events, static e => e.Injected);
            Assert.True(injected.IsGrowth);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    public static IEnumerable<object[]> RollbackCommitRules => new object[][]
    {
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.MainJournal,
            ResultCode: ResultCode.IoErr)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.MainJournal,
            ResultCode: ResultCode.Perm)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.MainJournal,
            Effect: FaultIoEffect.ShortWrite, ResultCode: ResultCode.IoErr)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.MainJournal,
            Effect: FaultIoEffect.TornWrite, ResultCode: ResultCode.IoErr,
            PartialBytes: 16)],
        [new FaultIoRule(FaultIoOperation.Sync, FileRole: FaultFileRole.MainJournal,
            ResultCode: ResultCode.IoErr)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.MainDatabase,
            ResultCode: ResultCode.Full)],
        [new FaultIoRule(FaultIoOperation.Sync, FileRole: FaultFileRole.MainDatabase,
            ResultCode: ResultCode.IoErr)],
        [new FaultIoRule(FaultIoOperation.Delete, FileRole: FaultFileRole.MainJournal,
            ResultCode: ResultCode.IoErr)],
    };

    [Theory]
    [MemberData(nameof(RollbackCommitRules))]
    public void RollbackJournalFault_NeverRecoversPartialTransaction(object ruleValue)
    {
        RunAtomicCommitFaultCampaign("rollback", Assert.IsType<FaultIoRule>(ruleValue));
    }

    [Fact]
    public void RollbackJournalTruncateFault_NeverRecoversPartialTransaction()
    {
        RunAtomicCommitFaultCampaign("truncate", new FaultIoRule(
            FaultIoOperation.Truncate, FileRole: FaultFileRole.MainJournal,
            ResultCode: ResultCode.IoErr));
    }

    [Fact]
    public void DatabaseGrowthFullFault_NeverRecoversPartialTransaction()
    {
        RunAtomicCommitFaultCampaign("delete", new FaultIoRule(
            FaultIoOperation.Write, FileRole: FaultFileRole.MainDatabase,
            ResultCode: ResultCode.Full, OnlyWhenGrowing: true));
    }

    public static IEnumerable<object[]> WalCommitRules => new object[][]
    {
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.Wal,
            ResultCode: ResultCode.Full)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.Wal,
            ResultCode: ResultCode.Perm)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.Wal,
            Effect: FaultIoEffect.ShortWrite, ResultCode: ResultCode.IoErr)],
        [new FaultIoRule(FaultIoOperation.Write, FileRole: FaultFileRole.Wal,
            Effect: FaultIoEffect.TornWrite, ResultCode: ResultCode.IoErr,
            PartialBytes: 16)],
        [new FaultIoRule(FaultIoOperation.Sync, FileRole: FaultFileRole.Wal,
            ResultCode: ResultCode.IoErr)],
    };

    [Theory]
    [MemberData(nameof(WalCommitRules))]
    public void WalFault_NeverRecoversPartialTransaction(object ruleValue)
    {
        RunAtomicCommitFaultCampaign("wal", Assert.IsType<FaultIoRule>(ruleValue));
    }

    [Theory]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainJournal, (int)FaultIoEffect.ReturnError)]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainJournal, (int)FaultIoEffect.ShortWrite)]
    [InlineData("delete", (int)FaultIoOperation.Sync, (int)FaultFileRole.MainJournal, (int)FaultIoEffect.ReturnError)]
    [InlineData("delete", (int)FaultIoOperation.Write, (int)FaultFileRole.MainDatabase, (int)FaultIoEffect.ReturnError)]
    [InlineData("delete", (int)FaultIoOperation.Sync, (int)FaultFileRole.MainDatabase, (int)FaultIoEffect.ReturnError)]
    [InlineData("wal", (int)FaultIoOperation.Write, (int)FaultFileRole.Wal, (int)FaultIoEffect.ReturnError)]
    [InlineData("wal", (int)FaultIoOperation.Write, (int)FaultFileRole.Wal, (int)FaultIoEffect.ShortWrite)]
    [InlineData("wal", (int)FaultIoOperation.Write, (int)FaultFileRole.Wal, (int)FaultIoEffect.TornWrite)]
    [InlineData("wal", (int)FaultIoOperation.Sync, (int)FaultFileRole.Wal, (int)FaultIoEffect.ReturnError)]
    public void EveryMatchingCommitOccurrence_PreservesAtomicRecovery(
        string journalMode,
        int operationValue,
        int roleValue,
        int effectValue)
    {
        var operation = (FaultIoOperation)operationValue;
        var role = (FaultFileRole)roleValue;
        var effect = (FaultIoEffect)effectValue;
        int occurrences = CountCommitOperations(journalMode, operation, role);
        Assert.True(occurrences > 0,
            $"The successful {journalMode} commit did not issue {operation} for {role}.");

        for (int occurrence = 1; occurrence <= occurrences; occurrence++)
        {
            RunAtomicCommitFaultCampaign(journalMode, new FaultIoRule(
                operation,
                Occurrence: occurrence,
                FileRole: role,
                Effect: effect,
                ResultCode: operation == FaultIoOperation.Write && role == FaultFileRole.MainDatabase
                    ? ResultCode.Full
                    : ResultCode.IoErr,
                PartialBytes: effect == FaultIoEffect.ReturnError ? 0 : 16));
        }
    }

    [Fact]
    public void WalCreationHeaderWriteFault_IsReportedAndLeavesDatabaseReadable()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "wal-create-header.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 149);
        SatsaviConnection? connection = null;
        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            connection.Open();
            DbHelper.Exec(connection,
                "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (1, 'baseline')");

            vfs.ClearLog();
            vfs.Arm(new FaultIoRule(FaultIoOperation.Write,
                FileRole: FaultFileRole.Wal, ResultCode: ResultCode.IoErr));
            Assert.Throws<SatsaviException>(() =>
                DbHelper.Query(connection, "PRAGMA journal_mode=WAL"));
            Assert.True(vfs.FaultInjected);
            vfs.Disarm();
            connection.Dispose();
            connection = null;
            SatsaviConnection.VirtualFileSystemFactory = null;

            using var reopened = new SatsaviConnection(path)
            {
                VerifyIntegrityOnOpen = true,
            };
            reopened.Open();
            Assert.Equal("baseline", DbHelper.Scalar(reopened,
                "SELECT value FROM durable WHERE id=1"));
        }
        finally
        {
            vfs.Disarm();
            SatsaviConnection.VirtualFileSystemFactory = null;
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void WalResetHeaderWriteFault_PreservesCommittedContent()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "wal-reset-header.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 151);
        SatsaviConnection? connection = null;
        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            connection.Open();
            DbHelper.Query(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection,
                "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (1, 'committed')");

            vfs.ClearLog();
            vfs.Arm(new FaultIoRule(FaultIoOperation.Write,
                FileRole: FaultFileRole.Wal, ResultCode: ResultCode.IoErr));
            Assert.Throws<SatsaviException>(() =>
                connection.Checkpoint(SatsaviCheckpointMode.Truncate));
            Assert.True(vfs.FaultInjected);
            vfs.Disarm();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
            connection = null;
            SatsaviConnection.VirtualFileSystemFactory = null;

            using var reopened = new SatsaviConnection(path)
            {
                VerifyIntegrityOnOpen = true,
            };
            reopened.Open();
            Assert.Equal("committed", DbHelper.Scalar(reopened,
                "SELECT value FROM durable WHERE id=1"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            vfs.Disarm();
            SatsaviConnection.VirtualFileSystemFactory = null;
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Theory]
    [InlineData((int)FaultIoEffect.ReturnError)]
    [InlineData((int)FaultIoEffect.ShortRead)]
    public void DatabaseReadFault_FailsClosed(int effectValue)
    {
        var effect = (FaultIoEffect)effectValue;
        string directory = NewDirectory();
        string path = Path.Combine(directory, "read-fault.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 43);
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
                DbHelper.Exec(setup, "INSERT INTO durable VALUES (1, 'baseline')");
            }

            vfs.Arm(new FaultIoRule(FaultIoOperation.Read,
                FileRole: FaultFileRole.MainDatabase, Effect: effect,
                ResultCode: ResultCode.IoErr, PartialBytes: 16));
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            using var connection = new SatsaviConnection(path);
            Assert.Throws<SatsaviException>(() => connection.Open());
            Assert.True(vfs.FaultInjected);
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void MainDatabaseLockFault_FailsWithoutChangingCommittedState()
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, "lock-fault.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 47);
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
                DbHelper.Exec(setup, "INSERT INTO durable VALUES (1, 'baseline')");
            }

            vfs.Arm(new FaultIoRule(FaultIoOperation.Lock,
                FileRole: FaultFileRole.MainDatabase, ResultCode: ResultCode.Busy));
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            using var connection = new SatsaviConnection(path);
            Assert.Throws<SatsaviException>(() => connection.Open());
            Assert.True(vfs.FaultInjected);
            SatsaviConnection.VirtualFileSystemFactory = null;

            using var recovered = DbHelper.OpenFile(path);
            Assert.Equal("baseline", DbHelper.Scalar(recovered,
                "SELECT value FROM durable WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static ResultCode Invoke(FaultIoOperation operation,
        FaultInjectingVfs vfs, IVirtualFile file, string path) => operation switch
    {
        FaultIoOperation.Open => vfs.Open(path + ".other",
            OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb,
            out _, out _),
        FaultIoOperation.Delete => vfs.Delete(path + ".delete", syncDir: true),
        FaultIoOperation.Access => vfs.Access(path, AccessType.Exists, out _),
        FaultIoOperation.Read => file.Read(new byte[8], 8, 0),
        FaultIoOperation.Write => file.Write(new byte[8], 8, 0),
        FaultIoOperation.Truncate => file.Truncate(8),
        FaultIoOperation.Sync => file.Sync(SyncFlags.Full),
        FaultIoOperation.FileSize => file.FileSize(out _),
        FaultIoOperation.Lock => file.Lock(LockType.Shared),
        FaultIoOperation.Unlock => file.Unlock(LockType.None),
        FaultIoOperation.CheckReservedLock => file.CheckReservedLock(out _),
        FaultIoOperation.FileControl => file.FileControl(FileControlOp.SizeHint, 128L),
        FaultIoOperation.ShmMap => file.ShmMap(0, 32, true, out _),
        FaultIoOperation.ShmLock => file.ShmLock(0, 1, ShmLockFlags.Exclusive),
        FaultIoOperation.ShmUnmap => file.ShmUnmap(false),
        FaultIoOperation.Fetch => file.Fetch(0, 8, out _),
        FaultIoOperation.Unfetch => file.Unfetch(0, Memory<byte>.Empty),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static void RunAtomicCommitFaultCampaign(string journalMode,
        FaultIoRule rule)
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, $"{journalMode}-atomic.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 101,
            journalMode: journalMode, durabilityMode: "FULL");
        SatsaviConnection? connection = null;
        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            connection.Open();
            if (journalMode == "wal")
            {
                DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
            }
            else
            {
                string requestedMode = journalMode == "rollback" ? "DELETE" :
                    journalMode.ToUpperInvariant();
                DbHelper.Query(connection, $"PRAGMA journal_mode={requestedMode}");
            }
            DbHelper.Exec(connection,
                "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (1, 'baseline')");
            if (journalMode == "wal")
                DbHelper.Query(connection, "PRAGMA wal_checkpoint(TRUNCATE)");

            vfs.ClearLog();
            vfs.Arm(rule);
            var failure = Record.Exception(() =>
            {
                DbHelper.Exec(connection, "BEGIN");
                DbHelper.Exec(connection, "UPDATE durable SET value='changed' WHERE id=1");
                DbHelper.Exec(connection, "INSERT INTO durable VALUES (2, 'two')");
                DbHelper.Exec(connection, "INSERT INTO durable VALUES (3, 'three')");
                if (rule.OnlyWhenGrowing)
                {
                    string payload = new('x', 1_000);
                    for (int id = 4; id < 40; id++)
                        DbHelper.Exec(connection,
                            $"INSERT INTO durable VALUES ({id}, '{payload}')");
                }
                DbHelper.Exec(connection, "COMMIT");
            });
            Assert.True(failure is SatsaviException,
                $"Expected SatsaviException, got {failure?.GetType().Name ?? "no exception"}; " +
                $"rule={rule}; events={string.Join(", ", vfs.Events.Select(static e =>
                    $"{e.Operation}:{e.FileRole}:{e.ResultCode}:injected={e.Injected}"))}");
            Assert.True(vfs.FaultInjected,
                $"Fault did not fire: {rule}. Events: {string.Join(", ", vfs.Events.Select(static e => e.Operation + ":" + e.FileRole))}");

            vfs.Disarm();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
            connection = null;
            SatsaviConnection.VirtualFileSystemFactory = null;

            using var recovered = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            recovered.Open();
            string value = DbHelper.Scalar(recovered,
                "SELECT value FROM durable WHERE id=1")!;
            string count = DbHelper.Scalar(recovered,
                "SELECT COUNT(*) FROM durable WHERE id IN (2,3)")!;
            bool oldState = value == "baseline" && count == "0";
            bool newState = value == "changed" && count == "2";
            Assert.True(oldState || newState,
                $"Recovered a partial transaction: value={value}, newRows={count}; rule={rule}");
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            vfs.Disarm();
            SatsaviConnection.VirtualFileSystemFactory = null;
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static int CountCommitOperations(
        string journalMode,
        FaultIoOperation operation,
        FaultFileRole role)
    {
        string directory = NewDirectory();
        string path = Path.Combine(directory, $"{journalMode}-count.satsavi");
        var vfs = new FaultInjectingVfs(new DefaultVfs(), seed: 97,
            journalMode: journalMode, durabilityMode: "FULL");
        SatsaviConnection? connection = null;
        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            connection.Open();
            if (journalMode == "wal")
            {
                DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
            }
            DbHelper.Exec(connection,
                "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (1, 'baseline')");
            if (journalMode == "wal")
                DbHelper.Query(connection, "PRAGMA wal_checkpoint(TRUNCATE)");

            vfs.ClearLog();
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "UPDATE durable SET value='changed' WHERE id=1");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (2, 'two')");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (3, 'three')");
            DbHelper.Exec(connection, "COMMIT");

            return vfs.Events.Count(e => e.Operation == operation && e.FileRole == role);
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static string NewDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_FaultVfs_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
