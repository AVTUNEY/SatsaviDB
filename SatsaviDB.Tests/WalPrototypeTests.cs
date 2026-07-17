using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalPrototypeTests
{
    [Fact]
    public void FullCommit_PromotesAndClearsStagedWalHead()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "PRAGMA synchronous=FULL");
            DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(connection, "CREATE TABLE staged_commit(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO staged_commit VALUES (1, 'durable')");

            using var index = new Storage.WalIndexFile(dbPath);
            Assert.True(index.ReadStagedState().IsEmpty);
            Assert.True(index.ReadState().CommittedFrame > 0);
            Assert.Equal("durable", DbHelper.Scalar(connection,
                "SELECT value FROM staged_commit WHERE id = 1"));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Checkpoint_PreservesWalGenerationWhileReaderSnapshotIsActive()
    {
        var (readerConnection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            DbHelper.Exec(readerConnection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(readerConnection, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(readerConnection, "CREATE TABLE checkpoint_rows(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(readerConnection, "INSERT INTO checkpoint_rows VALUES (1, 'before')");

            using var command = readerConnection.CreateCommand(
                "SELECT id, value FROM checkpoint_rows ORDER BY id");
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());

            using (var writer = DbHelper.OpenFile(dbPath))
            {
                writer.BusyTimeout = 1000;
                DbHelper.Exec(writer, "BEGIN IMMEDIATE");
                DbHelper.Exec(writer, "INSERT INTO checkpoint_rows VALUES (2, 'after')");
                DbHelper.Exec(writer, "COMMIT");
            }

            long walSizeBefore = new FileInfo(dbPath + "-wal").Length;
            using (var checkpointer = DbHelper.OpenFile(dbPath))
            {
                checkpointer.BusyTimeout = 1000;
                DbHelper.Query(checkpointer, "PRAGMA wal_checkpoint");
            }
            Assert.Equal(walSizeBefore, new FileInfo(dbPath + "-wal").Length);
            Assert.False(reader.Read());

            reader.Dispose();
            using (var checkpointer = DbHelper.OpenFile(dbPath))
                DbHelper.Query(checkpointer, "PRAGMA wal_checkpoint");
            Assert.Equal(32, new FileInfo(dbPath + "-wal").Length);
        }
        finally
        {
            readerConnection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void ActiveReader_KeepsStableWalSnapshotAcrossExternalCommit()
    {
        var (readerConnection, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(readerConnection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(readerConnection, "CREATE TABLE snapshot_rows(id INTEGER PRIMARY KEY, value TEXT)");
            for (int i = 1; i <= 600; i++)
                DbHelper.Exec(readerConnection, $"INSERT INTO snapshot_rows VALUES ({i}, 'before-{i:D4}-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx')");

            using var command = readerConnection.CreateCommand(
                "SELECT id, value FROM snapshot_rows ORDER BY id");
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));

            using (var writer = DbHelper.OpenFile(dbPath))
            {
                DbHelper.Exec(writer, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(writer, "UPDATE snapshot_rows SET value = 'after-0600' WHERE id = 600");
            }

            string? lastValue = null;
            while (reader.Read())
                lastValue = reader.GetString(1);

            Assert.Equal("before-0600-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx", lastValue);
            Assert.Equal("after-0600", DbHelper.Scalar(readerConnection,
                "SELECT value FROM snapshot_rows WHERE id = 600"));
        }
        finally
        {
            readerConnection.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void PragmaJournalModeWal_EnablesWal()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            Assert.Equal("delete", DbHelper.Scalar(conn, "PRAGMA journal_mode"));
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode"));
            Assert.True(File.Exists(dbPath + "-wal"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_WithWalFile_ReadsUncheckpointedContent()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? reopened = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_reopen(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO wal_reopen VALUES (1, 'from wal')");
            Assert.Equal("from wal", DbHelper.Scalar(conn, "SELECT name FROM wal_reopen WHERE id = 1"));
            conn.Dispose();

            Assert.True(File.Exists(dbPath + "-wal"));
            reopened = DbHelper.OpenFile(dbPath);

            Assert.Equal("wal", DbHelper.Scalar(reopened, "PRAGMA journal_mode"));
            Assert.Equal("from wal", DbHelper.Scalar(reopened, "SELECT name FROM wal_reopen WHERE id = 1"));
        }
        finally
        {
            reopened?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalCheckpoint_CopiesFramesToDatabase()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? reopened = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_checkpointed(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO wal_checkpointed VALUES (1, 'checkpointed')");

            var checkpoint = DbHelper.Query(conn, "PRAGMA wal_checkpoint");
            Assert.Single(checkpoint);
            Assert.Equal("0", checkpoint[0][0]);
            var nLog = int.Parse(checkpoint[0][1]);
            var nCkpt = int.Parse(checkpoint[0][2]);
            Assert.True(nLog > 0);
            Assert.True(nCkpt > 0);
            Assert.True(nCkpt <= nLog);
            conn.Dispose();

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("checkpointed", DbHelper.Scalar(reopened, "SELECT name FROM wal_checkpointed WHERE id = 1"));
        }
        finally
        {
            reopened?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalAutoCheckpoint_BoundsWalAtConfiguredFrameThreshold()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(conn, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(conn, "PRAGMA wal_autocheckpoint=1");
            DbHelper.Exec(conn, "CREATE TABLE auto_checkpoint(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(conn, "INSERT INTO auto_checkpoint VALUES (1, 'persisted')");

            Assert.Equal(32, new FileInfo(dbPath + "-wal").Length);
            Assert.Equal("persisted", DbHelper.Scalar(conn,
                "SELECT value FROM auto_checkpoint WHERE id = 1"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void BackgroundWalCheckpoint_CoalescesCommitsAndTruncatesWal()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(conn, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(conn, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(conn, "CREATE TABLE background_checkpoint(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Query(conn, "PRAGMA wal_checkpoint");

            conn.BusyTimeout = 1000;
            conn.BackgroundWalCheckpoint = true;
            DbHelper.Exec(conn, "PRAGMA wal_autocheckpoint=1");
            for (int id = 1; id <= 24; id++)
                DbHelper.Exec(conn, $"INSERT INTO background_checkpoint VALUES ({id}, 'value-{id}')");

            Assert.True(SpinWait.SpinUntil(() =>
            {
                try
                {
                    return new FileInfo(dbPath + "-wal").Length == 32 &&
                        conn.GetStorageMetrics().BackgroundCheckpointCompletions > 0;
                }
                catch (IOException)
                {
                    return false;
                }
            }, TimeSpan.FromSeconds(5)));

            var metrics = conn.GetStorageMetrics();
            Assert.True(metrics.BackgroundCheckpointRequests > 1);
            Assert.True(metrics.BackgroundCheckpointRuns > 0);
            Assert.True(metrics.BackgroundCheckpointCompletions > 0);
            Assert.True(metrics.BackgroundCheckpointRuns < metrics.BackgroundCheckpointRequests);
            Assert.Equal("24", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM background_checkpoint"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public async Task BackgroundWalCheckpoint_MultipleWritersShareSchedulerAndPreserveCommits()
    {
        var (owner, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(owner, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(owner, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(owner, "CREATE TABLE background_writers(id INTEGER PRIMARY KEY, writer INTEGER)");
            DbHelper.Query(owner, "PRAGMA wal_checkpoint");

            var connections = Enumerable.Range(0, 4).Select(_ =>
            {
                var writer = new SatsaviConnection(dbPath)
                {
                    BusyTimeout = 2000,
                    BackgroundWalCheckpoint = true,
                };
                writer.Open();
                writer.WalAutoCheckpoint = 4;
                return writer;
            }).ToArray();
            try
            {
                var writers = connections.Select((writer, writerId) => Task.Run(() =>
                {
                    for (int sequence = 0; sequence < 20; sequence++)
                    {
                        int id = writerId * 1000 + sequence;
                        DbHelper.Exec(writer,
                            $"INSERT INTO background_writers VALUES ({id}, {writerId})");
                    }
                })).ToArray();

                await Task.WhenAll(writers);
            }
            finally
            {
                foreach (var connection in connections)
                    connection.Dispose();
            }
            bool checkpointCompleted = SpinWait.SpinUntil(() =>
                new FileInfo(dbPath + "-wal").Length == 32 &&
                owner.GetStorageMetrics().BackgroundCheckpointCompletions > 0,
                TimeSpan.FromSeconds(5));
            var checkpointMetrics = owner.GetStorageMetrics();
            Assert.True(checkpointCompleted,
                $"WAL bytes={new FileInfo(dbPath + "-wal").Length}, " +
                $"requests={checkpointMetrics.BackgroundCheckpointRequests}, " +
                $"runs={checkpointMetrics.BackgroundCheckpointRuns}, " +
                $"completed={checkpointMetrics.BackgroundCheckpointCompletions}, " +
                $"busy={checkpointMetrics.BackgroundCheckpointBusy}, " +
                $"failures={checkpointMetrics.BackgroundCheckpointFailures}, " +
                $"ownerTxn={owner.Btree?.TxnState()}");

            Assert.Equal("80", DbHelper.Scalar(owner, "SELECT COUNT(*) FROM background_writers"));
            Assert.Equal("80", DbHelper.Scalar(owner, "SELECT COUNT(DISTINCT id) FROM background_writers"));
            var metrics = owner.GetStorageMetrics();
            Assert.True(metrics.BackgroundCheckpointRequests > 0);
            Assert.True(metrics.BackgroundCheckpointRuns < metrics.BackgroundCheckpointRequests);
            Assert.Equal("ok", DbHelper.Scalar(owner, "PRAGMA integrity_check"));
        }
        finally
        {
            owner.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalAutoCheckpoint_DefersForReader_ThenRetriesOnNextCommit()
    {
        var (writer, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(writer, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(writer, "PRAGMA wal_autocheckpoint=1");
            DbHelper.Exec(writer, "CREATE TABLE auto_busy(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(writer, "INSERT INTO auto_busy VALUES (1, 'one')");

            using var readerConnection = DbHelper.OpenFile(dbPath);
            using var command = readerConnection.CreateCommand("SELECT * FROM auto_busy");
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());

            DbHelper.Exec(writer, "INSERT INTO auto_busy VALUES (2, 'two')");
            Assert.True(new FileInfo(dbPath + "-wal").Length > 32);

            reader.Dispose();
            DbHelper.Exec(writer, "INSERT INTO auto_busy VALUES (3, 'three')");
            Assert.Equal(32, new FileInfo(dbPath + "-wal").Length);
        }
        finally
        {
            writer.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalMode_UpdateAndDeleteIndexedRows_ReportAffectedRowsAndPersist()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? reopened = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_write(id INTEGER PRIMARY KEY, amount INTEGER)");
            DbHelper.Exec(conn, "CREATE INDEX idx_wal_write_amount ON wal_write(amount)");
            DbHelper.Exec(conn, "INSERT INTO wal_write VALUES (1, 10)");
            DbHelper.Exec(conn, "INSERT INTO wal_write VALUES (2, 20)");
            DbHelper.Exec(conn, "INSERT INTO wal_write VALUES (3, 30)");

            using (var update = conn.CreateCommand())
            {
                update.CommandText = "UPDATE wal_write SET amount = amount + 1 WHERE id = 2";
                Assert.Equal(1, update.ExecuteNonQuery());
            }

            using (var delete = conn.CreateCommand())
            {
                delete.CommandText = "DELETE FROM wal_write WHERE id = 3";
                Assert.Equal(1, delete.ExecuteNonQuery());
            }

            Assert.Equal(new[] { "1:10", "2:21" }, DbHelper.Column(conn, "SELECT id || ':' || amount FROM wal_write ORDER BY id"));
            conn.Dispose();

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("wal", DbHelper.Scalar(reopened, "PRAGMA journal_mode"));
            Assert.Equal(new[] { "1:10", "2:21" }, DbHelper.Column(reopened, "SELECT id || ':' || amount FROM wal_write ORDER BY id"));
        }
        finally
        {
            reopened?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalMode_PreparedUpdateAndDeleteAfterBulkSeed_ReportAffectedRows()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE write_update(id INTEGER PRIMARY KEY, amount INTEGER)");
            DbHelper.Exec(conn, "CREATE TABLE write_delete(id INTEGER PRIMARY KEY, amount INTEGER)");

            DbHelper.Exec(conn, "BEGIN");
            using (var insertUpdate = conn.CreateCommand())
            {
                insertUpdate.CommandText = "INSERT INTO write_update(id, amount) VALUES (?1, ?2)";
                insertUpdate.Prepare();
                for (int i = 1; i <= 1000; i++)
                {
                    insertUpdate.Parameters.Clear();
                    insertUpdate.Parameters.AddWithValue("?1", i);
                    insertUpdate.Parameters.AddWithValue("?2", i);
                    insertUpdate.ExecuteNonQuery();
                }
            }

            using (var insertDelete = conn.CreateCommand())
            {
                insertDelete.CommandText = "INSERT INTO write_delete(id, amount) VALUES (?1, ?2)";
                insertDelete.Prepare();
                for (int i = 1; i <= 1000; i++)
                {
                    insertDelete.Parameters.Clear();
                    insertDelete.Parameters.AddWithValue("?1", i);
                    insertDelete.Parameters.AddWithValue("?2", i);
                    insertDelete.ExecuteNonQuery();
                }
            }
            DbHelper.Exec(conn, "COMMIT");
            Assert.Equal("5", DbHelper.Scalar(conn, "SELECT amount FROM write_update WHERE id = 5"));
            DbHelper.Exec(conn, "ANALYZE");

            Assert.Equal("5", DbHelper.Scalar(conn, "SELECT amount FROM write_update WHERE id = 5"));

            using (var update = conn.CreateCommand())
            {
                update.CommandText = "UPDATE write_update SET amount = amount + 1 WHERE id = ?1";
                update.Prepare();
                update.Parameters.AddWithValue("?1", 5);
                Assert.Equal(1, update.ExecuteNonQuery());
            }

            using (var delete = conn.CreateCommand())
            {
                delete.CommandText = "DELETE FROM write_delete WHERE id = ?1";
                delete.Prepare();
                delete.Parameters.AddWithValue("?1", 5);
                Assert.Equal(1, delete.ExecuteNonQuery());
            }

            Assert.Equal("6", DbHelper.Scalar(conn, "SELECT amount FROM write_update WHERE id = 5"));
            Assert.Equal("0", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM write_delete WHERE id = 5"));
        }
        finally
        {
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }
}
