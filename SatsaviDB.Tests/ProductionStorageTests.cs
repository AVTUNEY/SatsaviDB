using System.Buffers.Binary;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ProductionStorageTests
{
    [Fact]
    public void Open_RejectsUnsupportedReadVersion()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE versioned(id INTEGER PRIMARY KEY)");
            connection.Dispose();

            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                file.Position = DbHeader.ReadVersionOffset;
                file.WriteByte(99);
                file.Flush(true);
            }

            using var reopened = new SatsaviConnection(path);
            Assert.Throws<SatsaviException>(() => reopened.Open());
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Open_RejectsFutureSchemaFormat()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE versioned(id INTEGER PRIMARY KEY)");
            connection.Dispose();

            Span<byte> value = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(value, (uint)FileFormatVersion.Current + 1);
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                file.Position = DbHeader.SchemaFormatOffset;
                file.Write(value);
                file.Flush(true);
            }

            using var reopened = new SatsaviConnection(path);
            Assert.Throws<SatsaviException>(() => reopened.Open());
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void VerifyIntegrityOnOpen_AcceptsHealthyDatabase()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE healthy(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO healthy VALUES (1, 'ok')");
            connection.Dispose();

            using var verified = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            verified.Open();
            Assert.Equal("ok", DbHelper.Scalar(verified, "SELECT value FROM healthy WHERE id = 1"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void BackupDatabase_IncludesCommittedWalContent()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string backupPath = Path.Combine(tempDir, "backup.satsavi");
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "CREATE TABLE backed_up(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO backed_up VALUES (1, 'from-wal')");

            connection.BackupDatabase(backupPath);

            using var backup = DbHelper.OpenFile(backupPath);
            Assert.Equal("from-wal", DbHelper.Scalar(backup,
                "SELECT value FROM backed_up WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(backup, "PRAGMA integrity_check"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RestoreDatabase_ValidatesAndAtomicallyPublishesBackup()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string backupPath = Path.Combine(tempDir, "backup.satsavi");
        string restoredPath = Path.Combine(tempDir, "restored.satsavi");
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "CREATE TABLE restored(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO restored VALUES (1, 'durable')");
            connection.BackupDatabase(backupPath);

            SatsaviConnection.RestoreDatabase(backupPath, restoredPath);

            using var restored = new SatsaviConnection(restoredPath) { VerifyIntegrityOnOpen = true };
            restored.Open();
            Assert.Equal("durable", DbHelper.Scalar(restored,
                "SELECT value FROM restored WHERE id = 1"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RestoreDatabase_RefusesToOverwriteExistingDestination()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string backupPath = Path.Combine(tempDir, "backup.satsavi");
        string destination = Path.Combine(tempDir, "existing.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE source(id INTEGER PRIMARY KEY)");
            connection.BackupDatabase(backupPath);
            File.WriteAllText(destination, "do-not-replace");

            Assert.Throws<IOException>(() =>
                SatsaviConnection.RestoreDatabase(backupPath, destination));
            Assert.Equal("do-not-replace", File.ReadAllText(destination));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RestoreDatabase_CorruptBackupLeavesNoDestinationOrStagingFiles()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Restore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string backupPath = Path.Combine(tempDir, "corrupt.satsavi");
        string destination = Path.Combine(tempDir, "restored.satsavi");
        try
        {
            File.WriteAllBytes(backupPath, new byte[DbHeader.HeaderSize]);

            Assert.ThrowsAny<Exception>(() =>
                SatsaviConnection.RestoreDatabase(backupPath, destination));
            Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(tempDir, "*.restore-*.tmp"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void SameConnection_RejectsOverlappingOperationUntilReaderIsDisposed()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE concurrency(id INTEGER PRIMARY KEY, value TEXT)");
        DbHelper.Exec(connection, "INSERT INTO concurrency VALUES (1, 'one')");

        using var command = connection.CreateCommand("SELECT * FROM concurrency");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        var error = Assert.Throws<InvalidOperationException>(() =>
            DbHelper.Scalar(connection, "SELECT COUNT(*) FROM concurrency"));
        Assert.Contains("separate connection", error.Message);

        reader.Dispose();
        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT COUNT(*) FROM concurrency"));
    }

    [Theory]
    [InlineData(11)]
    [InlineData(29)]
    [InlineData(47)]
    [InlineData(71)]
    [InlineData(101)]
    [InlineData(131)]
    [InlineData(173)]
    [InlineData(211)]
    public void DeterministicCrashCampaign_RecoversValidFile(int seed)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Fault_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "fault.satsavi");
        bool useWal = (seed & 1) != 0;
        SatsaviConnection? connection = null;
        try
        {
            connection = DbHelper.OpenFile(path);
            if (useWal) DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "CREATE TABLE fault_rows(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO fault_rows VALUES (1, 'baseline')");

            var candidates = useWal
                ? new[]
                {
                    PagerCrashPoint.AfterWalFrameHeaderWrite,
                    PagerCrashPoint.AfterWalFrameDataWrite,
                    PagerCrashPoint.AfterWalSync,
                }
                : new[]
                {
                    PagerCrashPoint.AfterJournalHeaderWrite,
                    PagerCrashPoint.AfterJournalRecordWrite,
                    PagerCrashPoint.AfterJournalSync,
                    PagerCrashPoint.AfterDatabasePageWrite,
                    PagerCrashPoint.AfterDatabaseSync,
                };
            var selected = candidates[new Random(seed).Next(candidates.Length)];
            bool fired = false;
            PagerCrashInjection.Configure(point =>
            {
                if (fired || point != selected) return false;
                fired = true;
                return true;
            });

            Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(connection, "INSERT INTO fault_rows VALUES (2, 'interrupted')"));
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
            connection = null;

            using var recovered = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            recovered.Open();
            Assert.Equal("baseline", DbHelper.Scalar(recovered,
                "SELECT value FROM fault_rows WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void LargeBackup_ReportsMonotonicProgressAndRestoresAllRows()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string backupPath = Path.Combine(tempDir, "large-backup.satsavi");
        string restoredPath = Path.Combine(tempDir, "large-restored.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE large_backup(id INTEGER PRIMARY KEY, payload TEXT)");
            string payload = new('x', 8192);
            using (var tx = connection.BeginTransaction())
            {
                for (int i = 1; i <= 300; i++)
                    DbHelper.Exec(connection, $"INSERT INTO large_backup VALUES ({i}, '{payload}')");
                tx.Commit();
            }

            var backupProgress = new List<SatsaviBackupProgress>();
            connection.BackupDatabase(backupPath,
                new InlineProgress<SatsaviBackupProgress>(backupProgress.Add));
            AssertProgress(backupProgress);

            var restoreProgress = new List<SatsaviBackupProgress>();
            SatsaviConnection.RestoreDatabase(backupPath, restoredPath,
                new InlineProgress<SatsaviBackupProgress>(restoreProgress.Add));
            AssertProgress(restoreProgress);

            using var restored = DbHelper.OpenFile(restoredPath);
            Assert.Equal("300", DbHelper.Scalar(restored, "SELECT COUNT(*) FROM large_backup"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void CancelledBackup_DoesNotReplaceExistingBackupOrLeaveStageFile()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string backupPath = Path.Combine(tempDir, "protected-backup.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE cancellation(id INTEGER PRIMARY KEY, payload TEXT)");
            string payload = new('y', 8192);
            using (var tx = connection.BeginTransaction())
            {
                for (int i = 1; i <= 100; i++)
                    DbHelper.Exec(connection, $"INSERT INTO cancellation VALUES ({i}, '{payload}')");
                tx.Commit();
            }
            File.WriteAllText(backupPath, "existing-backup");

            using var cancellation = new CancellationTokenSource();
            var progress = new InlineProgress<SatsaviBackupProgress>(p =>
            {
                if (p.BytesCopied > 0) cancellation.Cancel();
            });
            Assert.Throws<OperationCanceledException>(() =>
                connection.BackupDatabase(backupPath, progress, cancellation.Token));

            Assert.Equal("existing-backup", File.ReadAllText(backupPath));
            Assert.Empty(Directory.GetFiles(tempDir, "*.backup-*.tmp"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void StorageMetrics_ReportWalCheckpointIoAndLockContention()
    {
        var (owner, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(owner, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(owner, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(owner, "CREATE TABLE metrics(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(owner, "INSERT INTO metrics VALUES (1, 'one')");

            var beforeCheckpoint = owner.GetStorageMetrics();
            Assert.True(beforeCheckpoint.WalFrames > 0);
            Assert.True(beforeCheckpoint.WalBytes > 32);
            Assert.True(beforeCheckpoint.WalBytesAppended > 32);
            Assert.True(beforeCheckpoint.WriteCalls > 0);
            Assert.True(beforeCheckpoint.BytesWritten > 0);
            Assert.True(beforeCheckpoint.FullSyncCalls > 0);
            Assert.Equal(beforeCheckpoint.SyncCalls, beforeCheckpoint.FullSyncCalls);
            Assert.True(beforeCheckpoint.WalFrameWriteMicroseconds > 0);
            Assert.True(beforeCheckpoint.WalSyncMicroseconds > 0);
            Assert.True(beforeCheckpoint.WalStageMicroseconds > 0);
            Assert.True(beforeCheckpoint.WalPublishMicroseconds > 0);
            Assert.True(beforeCheckpoint.WalLockHoldMicroseconds > 0);

            DbHelper.Query(owner, "PRAGMA wal_checkpoint");
            var afterCheckpoint = owner.GetStorageMetrics();
            Assert.Equal(0, afterCheckpoint.WalFrames);
            Assert.Equal(32, afterCheckpoint.WalBytes);
            Assert.True(afterCheckpoint.WalBytesAppended > beforeCheckpoint.WalBytesAppended);
            Assert.True(afterCheckpoint.CheckpointAttempts > beforeCheckpoint.CheckpointAttempts);
            Assert.True(afterCheckpoint.CheckpointCompletions > beforeCheckpoint.CheckpointCompletions);
            Assert.True(afterCheckpoint.CheckpointPages > beforeCheckpoint.CheckpointPages);

            using var contender = DbHelper.OpenFile(path);
            contender.BusyTimeout = 20;
            Assert.Equal(2, contender.GetStorageMetrics().ActiveConnections);
            DbHelper.Exec(owner, "BEGIN IMMEDIATE");
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(contender, "BEGIN IMMEDIATE"));
            DbHelper.Exec(owner, "ROLLBACK");
            var contention = contender.GetStorageMetrics();
            Assert.True(contention.LockContentions > 0);
            Assert.True(contention.WriterAdmissions > 0);
            Assert.True(contention.PeakWaitingWriters > 0);
            Assert.True(contention.WriterQueueWaitMilliseconds > 0);
            Assert.True(contention.WriterQueueWaitMicroseconds >=
                contention.WriterQueueWaitMilliseconds * 1000);
        }
        finally
        {
            owner.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void StorageMetrics_ReportCacheActivityAndBTreeSplits()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
        DbHelper.Exec(connection,
            "CREATE TABLE split_metrics(id INTEGER PRIMARY KEY, value TEXT)");
        SatsaviStorageMetrics before = connection.GetStorageMetrics();

        DbHelper.Exec(connection, "BEGIN");
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO split_metrics VALUES (?1, ?2)";
            insert.Prepare();
            var id = insert.Parameters.AddWithValue("?1", 0L);
            var value = insert.Parameters.AddWithValue("?2", string.Empty);
            for (int i = 1; i <= 1_000; i++)
            {
                id.SetInt64(i);
                value.SetText($"value-{i:D4}");
                insert.ExecuteNonQuery();
            }
        }
        DbHelper.Exec(connection, "COMMIT");

        SatsaviStorageMetrics after = connection.GetStorageMetrics();
        Assert.True(after.CacheHits > before.CacheHits);
        Assert.True(after.CacheMisses >= before.CacheMisses);
        Assert.True(after.CachedPages > 0);
        Assert.True(after.BTreeSplits > before.BTreeSplits);
    }

    [Fact]
    public void LargeIndexedTransaction_WritesDirtyPagesRatherThanOneFramePerMutation()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(connection,
                "CREATE TABLE batched(id INTEGER PRIMARY KEY, lookup_key INTEGER, value TEXT)");
            DbHelper.Exec(connection, "CREATE INDEX ix_batched_lookup ON batched(lookup_key)");
            DbHelper.Query(connection, "PRAGMA wal_checkpoint");
            Assert.Equal(0, connection.GetStorageMetrics().WalFrames);

            DbHelper.Exec(connection, "BEGIN IMMEDIATE");
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText =
                    "INSERT INTO batched(id, lookup_key, value) VALUES (?1, ?2, ?3)";
                insert.Prepare();
                var id = insert.Parameters.AddWithValue("?1", 0);
                var key = insert.Parameters.AddWithValue("?2", 0);
                var value = insert.Parameters.AddWithValue("?3", "");
                for (int i = 1; i <= 500; i++)
                {
                    id.SetInt64(i);
                    key.SetInt64(10_000 - i);
                    value.SetText($"value-{i:D4}");
                    Assert.Equal(1, insert.ExecuteNonQuery());
                }
            }
            DbHelper.Exec(connection, "COMMIT");

            int frames = connection.GetStorageMetrics().WalFrames;
            Assert.InRange(frames, 1, 499);
            Assert.Equal("250", DbHelper.Scalar(connection,
                "SELECT id FROM batched WHERE lookup_key = 9750"));
            Assert.Equal("500", DbHelper.Scalar(connection, "SELECT COUNT(*) FROM batched"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void CrossConnectionDdl_ReloadsSchemaButDataCommitKeepsPreparedStatementValid()
    {
        var (owner, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(owner, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(owner, "CREATE TABLE original(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(owner, "INSERT INTO original VALUES (1, 'one')");
            using var observer = DbHelper.OpenFile(path);

            using var prepared = observer.CreateCommand();
            prepared.CommandText = "SELECT value FROM original WHERE id = ?1";
            prepared.Prepare();
            var id = prepared.Parameters.AddWithValue("?1", 1);
            Assert.Equal("one", ReadSingleString(prepared));

            DbHelper.Exec(owner, "UPDATE original SET value = 'updated' WHERE id = 1");
            id.SetInt64(1);
            Assert.Equal("updated", ReadSingleString(prepared));

            long beforeCookie = Convert.ToInt64(DbHelper.Scalar(observer,
                "PRAGMA schema_version"));
            DbHelper.Exec(owner,
                "CREATE TABLE remote_table(id INTEGER PRIMARY KEY, amount INTEGER)");
            DbHelper.Exec(owner, "INSERT INTO remote_table VALUES (7, 70)");
            Assert.Equal("70", DbHelper.Scalar(observer,
                "SELECT amount FROM remote_table WHERE id = 7"));
            long afterCookie = Convert.ToInt64(DbHelper.Scalar(observer,
                "PRAGMA schema_version"));
            Assert.True(afterCookie > beforeCookie);

            DbHelper.Exec(owner, "DROP TABLE original");
            Assert.Throws<SatsaviException>(() =>
                DbHelper.Query(observer, "SELECT * FROM original"));
        }
        finally
        {
            owner.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }

        static string ReadSingleString(SatsaviCommand command)
        {
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            return reader.GetString(0)!;
        }
    }

    [Fact]
    public async Task SustainedWalStress_MultipleConnectionsPreserveAllCommits()
    {
        int seed = ReadWalStressSeed();
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Stress_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "stress.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=64");
                DbHelper.Exec(setup, "CREATE TABLE stress_rows(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
            }

            using var stopReaders = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 2).Select(_ => StartLongRunning(() =>
            {
                using var reader = OpenStressConnection(path);
                while (!stopReaders.IsCancellationRequested)
                {
                    try { DbHelper.Scalar(reader, "SELECT COUNT(*) FROM stress_rows"); }
                    catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy) { }
                }
            })).ToArray();

            const int writerCount = 4;
            const int writesPerWriter = 200;
            var writers = Enumerable.Range(0, writerCount).Select(writerId => StartLongRunning(() =>
            {
                var random = new Random(seed ^ (writerId * 7919));
                using var writer = OpenStressConnection(path);
                int beginRetries = 0;
                while (true)
                {
                    try
                    {
                        DbHelper.Exec(writer, "BEGIN IMMEDIATE");
                        break;
                    }
                    catch (SatsaviException ex) when (
                        ex.SatsaviErrorCode == (int)ResultCode.Busy && beginRetries++ < 100)
                    {
                        Thread.Sleep(5);
                    }
                }
                for (int sequence = 0; sequence < writesPerWriter; sequence++)
                {
                    if ((sequence & 15) == 0)
                        Thread.SpinWait(random.Next(1, 512));
                    int id = writerId * 1000 + sequence + 1;
                    DbHelper.Exec(writer,
                        $"INSERT INTO stress_rows VALUES ({id}, {writerId}, {sequence})");
                }
                DbHelper.Exec(writer, "COMMIT");
            })).ToArray();

            try
            {
                await Task.WhenAll(writers);
            }
            catch (Exception ex)
            {
                stopReaders.Cancel();
                await Task.WhenAll(readers);
                string evidence = CaptureWalFailure(path,
                    "SustainedWalStress_MultipleConnectionsPreserveAllCommits",
                    $"{seed};writers=4;writesPerWriter=200;autocheckpoint=64", ex);
                throw new Xunit.Sdk.XunitException(
                    $"{ex.Message} WAL evidence: {evidence}", ex);
            }
            stopReaders.Cancel();
            await Task.WhenAll(readers);

            using var verified = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            verified.Open();
            DbHelper.Query(verified, "PRAGMA wal_checkpoint");
            Assert.Equal((writerCount * writesPerWriter).ToString(),
                DbHelper.Scalar(verified, "SELECT COUNT(*) FROM stress_rows"));
            Assert.Equal((writerCount * writesPerWriter).ToString(), DbHelper.Scalar(verified,
                "SELECT COUNT(DISTINCT id) FROM stress_rows"));
            Assert.Equal("ok", DbHelper.Scalar(verified, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void ConsecutiveSameWriter_ReusesCache_ButWriterHandoffReloads()
    {
        var (first, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(first, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(first, "CREATE TABLE cache_handoff(id INTEGER PRIMARY KEY, value TEXT)");

            using var firstInsert = first.CreateCommand();
            firstInsert.CommandText = "INSERT INTO cache_handoff VALUES (?1, 'first')";
            firstInsert.Parameters.AddWithValue("?1", 1);
            firstInsert.Prepare();
            firstInsert.ExecuteNonQuery();
            long afterFirstWrite = first.StorageCacheClearCount;
            firstInsert.Parameters[0].Value = 2;
            firstInsert.ExecuteNonQuery();
            Assert.Equal(afterFirstWrite, first.StorageCacheClearCount);

            using var second = DbHelper.OpenFile(path);
            DbHelper.Exec(second, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(second,
                "INSERT INTO cache_handoff VALUES (3, 'second')");

            long beforeHandoffBack = first.StorageCacheClearCount;
            firstInsert.Parameters[0].Value = 4;
            firstInsert.ExecuteNonQuery();
            Assert.True(first.StorageCacheClearCount > beforeHandoffBack);
            Assert.Equal("4", DbHelper.Scalar(first,
                "SELECT COUNT(*) FROM cache_handoff"));
        }
        finally
        {
            first.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void SelectiveWriterRebase_AlternatingWritersPreserveRowsAndSecondaryIndex()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Rebase_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "selective-rebase.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA synchronous=NORMAL");
                DbHelper.Exec(setup,
                    "CREATE TABLE items(id INTEGER PRIMARY KEY, category INTEGER, payload TEXT)");
                DbHelper.Exec(setup, "CREATE INDEX idx_items_category ON items(category)");
            }

            using var first = OpenStressConnection(path);
            using var second = OpenStressConnection(path);
            DbHelper.Exec(first, "PRAGMA synchronous=NORMAL");
            DbHelper.Exec(second, "PRAGMA synchronous=NORMAL");

            for (int id = 1; id <= 100; id++)
                DbHelper.Exec(first,
                    $"INSERT INTO items VALUES ({id}, {id % 5}, 'first-{id}')");

            // Warm the first connection's table and index pages before another
            // writer publishes changes to both structures.
            Assert.Equal("20", DbHelper.Scalar(first,
                "SELECT COUNT(*) FROM items WHERE category = 3"));

            for (int id = 101; id <= 150; id++)
                DbHelper.Exec(second,
                    $"INSERT INTO items VALUES ({id}, {id % 5}, 'second-{id}')");
            DbHelper.Exec(second,
                "UPDATE items SET category = 9 WHERE id >= 1 AND id <= 10");

            // Switching back must invalidate only changed cached pages while
            // rebuilding connection-local logical index state as required.
            Assert.Equal("10", DbHelper.Scalar(first,
                "SELECT COUNT(*) FROM items WHERE category = 9"));
            DbHelper.Exec(first,
                "UPDATE items SET payload = 'observed' WHERE category = 9");
            DbHelper.Exec(first, "DELETE FROM items WHERE id IN (125, 150)");
            DbHelper.Exec(first, "INSERT INTO items VALUES (151, 9, 'last')");

            using var verified = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            verified.Open();
            Assert.Equal("149", DbHelper.Scalar(verified, "SELECT COUNT(*) FROM items"));
            Assert.Equal("11", DbHelper.Scalar(verified,
                "SELECT COUNT(*) FROM items WHERE category = 9"));
            Assert.Equal("10", DbHelper.Scalar(verified,
                "SELECT COUNT(*) FROM items WHERE category = 9 AND payload = 'observed'"));
            Assert.Equal("0", DbHelper.Scalar(verified,
                "SELECT COUNT(*) FROM items WHERE id IN (125, 150)"));
            Assert.Equal("ok", DbHelper.Scalar(verified, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void AlternatingAutocommitWriters_AlwaysBuildOnPublishedHead()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Alternating_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "alternating.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(setup, "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER)");
            }

            using var first = OpenStressConnection(path);
            using var second = OpenStressConnection(path);
            for (int id = 1; id <= 40; id++)
            {
                var writer = (id & 1) == 0 ? second : first;
                DbHelper.Exec(writer, $"INSERT INTO commits VALUES ({id}, {id & 1})");
                using var verifier = DbHelper.OpenFile(path);
                Assert.Equal(id.ToString(), DbHelper.Scalar(verifier, "SELECT COUNT(*) FROM commits"));
            }
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public async Task ParallelAutocommitWriters_PreserveEveryAcknowledgedCommit()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_ParallelAuto_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "parallel.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(setup, "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
            }

            const int writerCount = 4;
            const int writesPerWriter = 100;
            var tasks = Enumerable.Range(0, writerCount).Select(writerId => Task.Run(() =>
            {
                using var writer = OpenStressConnection(path);
                for (int sequence = 0; sequence < writesPerWriter; sequence++)
                {
                    int retries = 0;
                    while (true)
                    {
                        try
                        {
                            int id = writerId * 1000 + sequence;
                            DbHelper.Exec(writer,
                                $"INSERT INTO commits VALUES ({id}, {writerId}, {sequence})");
                            break;
                        }
                        catch (SatsaviException ex) when (
                            ex.SatsaviErrorCode == (int)ResultCode.Busy && retries++ < 100)
                        {
                            Thread.Sleep(2);
                        }
                    }
                }
            }));
            await Task.WhenAll(tasks);

            using var verified = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            verified.Open();
            var actualIds = DbHelper.Query(verified, "SELECT id FROM commits ORDER BY id")
                .Select(static row => int.Parse(row[0]))
                .ToHashSet();
            var missingIds = Enumerable.Range(0, writerCount)
                .SelectMany(writer => Enumerable.Range(0, writesPerWriter)
                    .Select(sequence => writer * 1000 + sequence))
                .Where(id => !actualIds.Contains(id))
                .ToArray();
            Assert.True(actualIds.Count == writerCount * writesPerWriter,
                $"actual={actualIds.Count}; missing={string.Join(',', missingIds)}");
            Assert.Equal("ok", DbHelper.Scalar(verified, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public async Task RepeatedParallelAutocommitWriters_NeverOverwritePublishedHead()
    {
        int seed = ReadWalStressSeed();
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_RepeatedParallel_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string currentPath = "";
        int currentRound = -1;
        try
        {
            const int rounds = 6;
            const int writerCount = 4;
            const int writesPerWriter = 50;
            for (int round = 0; round < rounds; round++)
            {
                string path = Path.Combine(tempDir, $"round-{round}.satsavi");
                currentPath = path;
                currentRound = round;
                using (var setup = DbHelper.OpenFile(path))
                {
                    DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                    DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                    DbHelper.Exec(setup,
                        "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
                }

                var tasks = Enumerable.Range(0, writerCount).Select(writerId => Task.Run(() =>
                {
                    var random = new Random(seed ^ (round * 104729) ^
                        (writerId * 7919));
                    using var writer = OpenStressConnection(path);
                    for (int sequence = 0; sequence < writesPerWriter; sequence++)
                    {
                        if ((sequence & 7) == 0)
                            Thread.SpinWait(random.Next(1, 512));
                        int id = writerId * 1000 + sequence;
                        int retries = 0;
                        while (true)
                        {
                            try
                            {
                                DbHelper.Exec(writer,
                                    $"INSERT INTO commits VALUES ({id}, {writerId}, {sequence})");
                                break;
                            }
                            catch (SatsaviException ex) when (
                                ex.SatsaviErrorCode == (int)ResultCode.Busy && retries++ < 100)
                            {
                                Thread.Sleep(2);
                            }
                        }
                    }
                })).ToArray();
                await Task.WhenAll(tasks);

                using var verified = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
                verified.Open();
                string expected = (writerCount * writesPerWriter).ToString();
                var actualIds = DbHelper.Query(verified, "SELECT id FROM commits ORDER BY id")
                    .Select(static row => int.Parse(row[0]))
                    .ToHashSet();
                var missingIds = Enumerable.Range(0, writerCount)
                    .SelectMany(writer => Enumerable.Range(0, writesPerWriter)
                        .Select(sequence => writer * 1000 + sequence))
                    .Where(id => !actualIds.Contains(id))
                    .ToArray();
                Assert.True(actualIds.Count == writerCount * writesPerWriter,
                    $"round={round}; actual={actualIds.Count}; missing={string.Join(',', missingIds)}; " +
                    $"walFrames={verified.GetStorageMetrics().WalFrames}");
                Assert.Equal(expected, DbHelper.Scalar(verified, "SELECT COUNT(DISTINCT id) FROM commits"));
                Assert.Equal("ok", DbHelper.Scalar(verified, "PRAGMA integrity_check"));
            }
        }
        catch (Exception ex) when (!string.IsNullOrEmpty(currentPath))
        {
            string evidence = CaptureWalFailure(currentPath,
                "RepeatedParallelAutocommitWriters_NeverOverwritePublishedHead",
                $"{seed};round={currentRound};writers=4;writesPerWriter=50", ex);
            throw new Xunit.Sdk.XunitException(
                $"{ex.Message} WAL evidence: {evidence}", ex);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void InterleavedPrimaryKeys_PreserveEveryInsertedRowAcrossSplits()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            using (connection)
            {
                DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(connection,
                    "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
                for (int sequence = 0; sequence < 100; sequence++)
                for (int writer = 0; writer < 4; writer++)
                {
                    int id = writer * 1000 + sequence;
                    DbHelper.Exec(connection,
                        $"INSERT INTO commits VALUES ({id}, {writer}, {sequence})");
                }
            }

            using var verified = DbHelper.OpenFile(Path.Combine(tempDir, "test.satsavi"));
            Assert.Equal("400", DbHelper.Scalar(verified, "SELECT COUNT(*) FROM commits"));
            Assert.Equal("ok", DbHelper.Scalar(verified, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RoundRobinConnections_PreserveEveryAcknowledgedCommit()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_RoundRobin_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "round-robin.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(setup,
                    "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
            }
            var writers = Enumerable.Range(0, 4).Select(_ => OpenStressConnection(path)).ToArray();
            try
            {
                for (int sequence = 0; sequence < 100; sequence++)
                for (int writer = 0; writer < writers.Length; writer++)
                {
                    int id = writer * 1000 + sequence;
                    DbHelper.Exec(writers[writer],
                        $"INSERT INTO commits VALUES ({id}, {writer}, {sequence})");
                }
            }
            finally
            {
                foreach (var writer in writers) writer.Dispose();
            }
            using var verified = DbHelper.OpenFile(path);
            Assert.Equal("400", DbHelper.Scalar(verified, "SELECT COUNT(*) FROM commits"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData(17)]
    [InlineData(73)]
    [InlineData(211)]
    [InlineData(997)]
    public void SeededWriterSchedules_PreserveEveryAcknowledgedCommit(int seed)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_SeededSchedule_{seed}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "seeded.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(setup,
                    "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
            }

            var writers = Enumerable.Range(0, 4).Select(_ => OpenStressConnection(path)).ToArray();
            var next = new int[writers.Length];
            var random = new Random(seed);
            try
            {
                for (int inserted = 0; inserted < 400; inserted++)
                {
                    var active = new int[4];
                    int activeCount = 0;
                    for (int writer = 0; writer < writers.Length; writer++)
                        if (next[writer] < 100) active[activeCount++] = writer;
                    int selected = active[random.Next(activeCount)];
                    int sequence = next[selected]++;
                    int id = selected * 1000 + sequence;
                    DbHelper.Exec(writers[selected],
                        $"INSERT INTO commits VALUES ({id}, {selected}, {sequence})");
                }
            }
            finally
            {
                foreach (var writer in writers) writer.Dispose();
            }

            using var verified = DbHelper.OpenFile(path);
            var ids = DbHelper.Query(verified, "SELECT id FROM commits ORDER BY id")
                .Select(static row => int.Parse(row[0])).ToHashSet();
            var missing = Enumerable.Range(0, 4)
                .SelectMany(writer => Enumerable.Range(0, 100)
                    .Select(sequence => writer * 1000 + sequence))
                .Where(id => !ids.Contains(id)).ToArray();
            Assert.True(ids.Count == 400,
                $"seed={seed}; actual={ids.Count}; missing={string.Join(',', missing)}");
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void CapturedWriterSchedule_PreservesEarlyRows()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_CapturedSchedule_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string path = Path.Combine(tempDir, "captured.satsavi");
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(setup,
                    "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");
            }
            var writers = Enumerable.Range(0, 4).Select(_ => OpenStressConnection(path)).ToArray();
            try
            {
                RunRange(writers[0], 0, 0, 17);
                RunRange(writers[3], 3, 0, 48);
                RunRange(writers[0], 0, 17, 100);
                RunRange(writers[1], 1, 0, 78);
                RunRange(writers[2], 2, 0, 13);
                RunRange(writers[1], 1, 78, 100);
                RunRange(writers[3], 3, 48, 100);
                RunRange(writers[2], 2, 13, 100);
            }
            finally
            {
                foreach (var writer in writers) writer.Dispose();
            }
            using var verified = DbHelper.OpenFile(path);
            Assert.Equal("400", DbHelper.Scalar(verified, "SELECT COUNT(*) FROM commits"));
            Assert.Equal("1", DbHelper.Scalar(verified, "SELECT COUNT(*) FROM commits WHERE id = 1"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }

        static void RunRange(SatsaviConnection connection, int writer, int start, int end)
            => Task.Run(() => InsertRange(connection, writer, start, end)).GetAwaiter().GetResult();

        static void InsertRange(SatsaviConnection connection, int writer, int start, int end)
        {
            for (int sequence = start; sequence < end; sequence++)
            {
                int id = writer * 1000 + sequence;
                DbHelper.Exec(connection,
                    $"INSERT INTO commits VALUES ({id}, {writer}, {sequence})");
            }
        }
    }

    [Fact]
    public void CheckpointModes_ExposeProgressAndControlWalRecycling()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(connection,
                "CREATE TABLE checkpoint_modes(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection,
                "INSERT INTO checkpoint_modes VALUES (1, 'one')");

            var progress = new List<SatsaviCheckpointProgress>();
            var full = connection.Checkpoint(SatsaviCheckpointMode.Full,
                new InlineProgress<SatsaviCheckpointProgress>(progress.Add));
            Assert.False(full.Busy);
            Assert.True(full.WalFrames > 0);
            Assert.True(connection.GetStorageMetrics().WalFrames > 0);
            Assert.Equal(2, progress.Count);
            Assert.True(progress[^1].Completed);

            long retainedSize = new FileInfo(path + "-wal").Length;
            var restart = connection.Checkpoint(SatsaviCheckpointMode.Restart);
            Assert.False(restart.Busy);
            Assert.Equal(0, connection.GetStorageMetrics().WalFrames);
            Assert.Equal(retainedSize, new FileInfo(path + "-wal").Length);

            DbHelper.Exec(connection,
                "INSERT INTO checkpoint_modes VALUES (2, 'two')");
            var truncate = connection.Checkpoint(SatsaviCheckpointMode.Truncate);
            Assert.False(truncate.Busy);
            Assert.Equal(0, connection.GetStorageMetrics().WalFrames);
            Assert.Equal(32, new FileInfo(path + "-wal").Length);
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalBackpressure_BlocksAtHardLimitThenRecoversAfterReaderCloses()
    {
        var (writer, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(writer, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(writer, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(writer,
                "CREATE TABLE bounded_wal(id INTEGER PRIMARY KEY, value TEXT)");
            writer.Checkpoint(SatsaviCheckpointMode.Truncate);
            DbHelper.Exec(writer, "INSERT INTO bounded_wal VALUES (1, 'one')");

            using var readerConnection = DbHelper.OpenFile(
                Path.Combine(tempDir, "test.satsavi"));
            using var command = readerConnection.CreateCommand(
                "SELECT * FROM bounded_wal ORDER BY id");
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());

            var events = new List<SatsaviDiagnosticEvent>();
            writer.DiagnosticListener = events.Add;
            writer.WalMaxFrames = 1;
            writer.BusyTimeout = 0;
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(writer,
                "INSERT INTO bounded_wal VALUES (2, 'blocked')"));
            Assert.Contains(events, item =>
                item.Kind == SatsaviDiagnosticKind.WalBackpressureTimeout);
            Assert.Equal("wal-backpressure", writer.GetHealthSnapshot().Status);

            reader.Dispose();
            writer.BusyTimeout = 1_000;
            DbHelper.Exec(writer,
                "INSERT INTO bounded_wal VALUES (2, 'committed')");
            Assert.True(writer.GetStorageMetrics().WalBackpressureEvents >= 2);
            Assert.Equal("committed", DbHelper.Scalar(writer,
                "SELECT value FROM bounded_wal WHERE id = 2"));
        }
        finally
        {
            writer.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void NormalDurability_IsExplicitAndAvoidsPerCommitFullSync()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "CREATE TABLE normal_mode(id INTEGER PRIMARY KEY)");
            connection.Checkpoint(SatsaviCheckpointMode.Truncate);
            long syncs = connection.GetStorageMetrics().FullSyncCalls;

            connection.DurabilityMode = SatsaviDurabilityMode.Normal;
            DbHelper.Exec(connection, "INSERT INTO normal_mode VALUES (1)");

            Assert.Equal(SatsaviDurabilityMode.Normal, connection.DurabilityMode);
            Assert.Equal(syncs, connection.GetStorageMetrics().FullSyncCalls);
            Assert.Equal("NORMAL", connection.GetHealthSnapshot().DurabilityMode);
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private static void AssertProgress(List<SatsaviBackupProgress> values)
    {
        Assert.NotEmpty(values);
        Assert.Equal(0, values[0].BytesCopied);
        Assert.Equal(values[^1].TotalBytes, values[^1].BytesCopied);
        for (int i = 1; i < values.Count; i++)
        {
            Assert.Equal(values[0].TotalBytes, values[i].TotalBytes);
            Assert.True(values[i].BytesCopied >= values[i - 1].BytesCopied);
        }
    }

    private static SatsaviConnection OpenStressConnection(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            var connection = new SatsaviConnection(path) { BusyTimeout = 1000 };
            connection.WalAutoCheckpoint = 0;
            try
            {
                connection.Open();
                return connection;
            }
            catch (SatsaviException ex) when (
                attempt < 200 && ex.SatsaviErrorCode is (int)ResultCode.Busy or (int)ResultCode.CantOpen)
            {
                connection.Dispose();
                Thread.Sleep(10);
            }
        }
    }

    private static Task StartLongRunning(Action action)
        => Task.Factory.StartNew(action, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static string CaptureWalFailure(string databasePath, string scenario,
        string seed, Exception exception)
    {
        string root = Environment.GetEnvironmentVariable("SATSAVI_WAL_FAILURE_DIR") ??
            Path.Combine(Path.GetTempPath(), "SatsaviDB_WalFailures");
        string destination = Path.Combine(root,
            $"{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}-{Environment.ProcessId}");
        Directory.CreateDirectory(destination);

        WalIndexDiagnosticSnapshot snapshot;
        using (var index = new WalIndexFile(databasePath))
            snapshot = index.CaptureDiagnosticSnapshot();

        string sourceDirectory = Path.GetDirectoryName(databasePath)!;
        foreach (string file in Directory.EnumerateFiles(sourceDirectory))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)),
                overwrite: true);

        var lines = new List<string>
        {
            $"utc={DateTime.UtcNow:O}",
            $"scenario={scenario}",
            $"seed={seed}",
            $"exception={exception.GetType().FullName}",
            $"message={exception.Message}",
            $"resultCode={(exception as SatsaviException)?.SatsaviErrorCode}",
            $"published={snapshot.Published}",
            $"staged={snapshot.Staged}",
            $"processIds={string.Join(',', snapshot.ProcessIds)}",
            $"writerLockHeld={snapshot.WriterLockHeld}",
            $"coordinationLockHeld={snapshot.CoordinationLockHeld}",
        };
        foreach (var reader in snapshot.Readers)
            lines.Add($"reader={reader}");
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string file = databasePath + suffix;
            lines.Add($"file[{suffix}]={
                (File.Exists(file) ? new FileInfo(file).Length : -1)}");
        }
        string walPath = databasePath + "-wal";
        if (File.Exists(walPath))
        {
            using var wal = new FileStream(walPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[32];
            int read = wal.Read(header);
            lines.Add($"walHeader={Convert.ToHexString(header[..read])}");
        }
        File.WriteAllLines(Path.Combine(destination, "diagnostics.txt"), lines);
        Console.Error.WriteLine($"Preserved WAL failure evidence at {destination}");
        return destination;
    }

    private static int ReadWalStressSeed()
        => int.TryParse(Environment.GetEnvironmentVariable("SATSAVI_WAL_STRESS_SEED"),
            out int seed)
            ? seed
            : 913_733;

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
