using System.Buffers.Binary;
using System.IO;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class WalCrashRecoveryTests
{
    [Theory]
    [InlineData((int)PagerCrashPoint.AfterWalIndexStagedFrameMapWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalIndexStagedHeaderWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalIndexPublishedFrameMapWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalIndexPublishedHeaderWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalIndexStagedClear)]
    public void Reopen_AfterWalIndexPublicationCrash_RecoversAtomicCommit(
        int crashPointValue)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            PagerCrashInjection.Configure(point => point == crashPoint);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'index-crash')"));
            Assert.Equal(crashPoint, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = new SatsaviConnection(dbPath) { VerifyIntegrityOnOpen = true };
            recovered.Open();
            Assert.Equal("baseline", DbHelper.Scalar(recovered,
                "SELECT name FROM wal_crash WHERE id = 1"));
            string? pending = DbHelper.Scalar(recovered,
                "SELECT name FROM wal_crash WHERE id = 2");
            Assert.True(pending is null or "index-crash");
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterWalFrameHeaderCrash_IgnoresIncompleteFrame()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalFrameHeaderWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'pending')"));
            Assert.Equal(PagerCrashPoint.AfterWalFrameHeaderWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterWalFrameDataCrash_KeepsSingleFrameCommit()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalFrameDataWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'committed')"));
            Assert.Equal(PagerCrashPoint.AfterWalFrameDataWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("committed", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterWalSyncCrash_KeepsCommittedWrite()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalSync);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'synced')"));
            Assert.Equal(PagerCrashPoint.AfterWalSync, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("synced", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterFirstWalFrameDataCrash_IgnoresPartialMultiPageCommit()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_a(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "CREATE TABLE wal_b(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO wal_a VALUES (1, 'a-baseline')");
            DbHelper.Exec(conn, "INSERT INTO wal_b VALUES (1, 'b-baseline')");
            DbHelper.Query(conn, "PRAGMA wal_checkpoint");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalFrameDataWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
            {
                DbHelper.Exec(conn, "BEGIN");
                DbHelper.Exec(conn, "INSERT INTO wal_a VALUES (2, 'a-pending')");
                DbHelper.Exec(conn, "INSERT INTO wal_b VALUES (2, 'b-pending')");
                DbHelper.Exec(conn, "COMMIT");
            });
            Assert.Equal(PagerCrashPoint.AfterWalFrameDataWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("a-baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_a WHERE id = 1"));
            Assert.Equal("b-baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_b WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_a WHERE id = 2"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_b WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointPageWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointDbSync)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointHeaderWrite)]
    public void Reopen_AfterWalCheckpointCrash_KeepsCommittedContent(int crashPointValue)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'checkpointed')");

            PagerCrashInjection.Configure(point => point == crashPoint);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Query(conn, "PRAGMA wal_checkpoint"));
            Assert.Equal(crashPoint, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("checkpointed", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointPageWrite)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointDbSync)]
    [InlineData((int)PagerCrashPoint.AfterWalCheckpointHeaderWrite)]
    public void Reopen_AfterCrashWhileLeavingWal_KeepsCommittedContent(int crashPointValue)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'before-switch')");

            PagerCrashInjection.Configure(point => point == crashPoint);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Query(conn, "PRAGMA journal_mode=delete"));
            Assert.Equal(crashPoint, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("before-switch", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
            Assert.Equal("delete", DbHelper.Scalar(recovered, "PRAGMA journal_mode=delete"));
            Assert.False(File.Exists(dbPath + "-wal"));
            Assert.Equal("before-switch", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterWalFrameChecksumCorruption_IgnoresCorruptCommit()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        string walPath = dbPath + "-wal";
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'corrupt')");
            conn.SimulateCrashCloseForTests();

            using (var fs = new FileStream(walPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.Position = 32 + 24;
                int b = fs.ReadByte();
                Assert.NotEqual(-1, b);
                fs.Position = 32 + 24;
                fs.WriteByte((byte)(b ^ 0xff));
                fs.Flush(true);
            }

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterIncompleteWalTail_AppliesPriorCommittedFrames()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        string walPath = dbPath + "-wal";
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'committed')");
            conn.SimulateCrashCloseForTests();

            using (var fs = new FileStream(walPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
            {
                fs.Position = fs.Length;
                Span<byte> frameHeader = stackalloc byte[24];
                BinaryPrimitives.WriteUInt32BigEndian(frameHeader, 1);
                BinaryPrimitives.WriteUInt32BigEndian(frameHeader[4..], 1);
                fs.Write(frameHeader);
                fs.Flush(true);
            }

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("committed", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_RepeatedlyWithExistingWal_IsIdempotent()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? firstRecovery = null;
        SatsaviConnection? secondRecovery = null;

        try
        {
            DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'recovered')");
            conn.SimulateCrashCloseForTests();

            firstRecovery = DbHelper.OpenFile(dbPath);
            Assert.Equal("baseline", DbHelper.Scalar(firstRecovery, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("recovered", DbHelper.Scalar(firstRecovery, "SELECT name FROM wal_crash WHERE id = 2"));
            firstRecovery.Dispose();
            firstRecovery = null;

            secondRecovery = DbHelper.OpenFile(dbPath);
            Assert.Equal("baseline", DbHelper.Scalar(secondRecovery, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("recovered", DbHelper.Scalar(secondRecovery, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            secondRecovery?.Dispose();
            firstRecovery?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Wal_CheckpointAfterReopenAndMoreWrites_PreservesRows()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_loop(id INTEGER PRIMARY KEY, amount INTEGER)");

            InsertWalLoopRows(conn, 1, 50);
            Assert.Equal("50", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM wal_loop"));

            conn.Dispose();
            conn = DbHelper.OpenFile(dbPath);
            InsertWalLoopRows(conn, 51, 10);
            Assert.Equal("60", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM wal_loop"));

            conn.Dispose();
            conn = DbHelper.OpenFile(dbPath);
            InsertWalLoopRows(conn, 61, 10);
            Assert.Equal("70", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM wal_loop"));

            conn.Dispose();
            conn = DbHelper.OpenFile(dbPath);
            Assert.Equal("70", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM wal_loop"));

            var checkpoint = DbHelper.Query(conn, "PRAGMA wal_checkpoint");
            Assert.Single(checkpoint);
            Assert.Equal("70", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM wal_loop"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private static (SatsaviConnection Conn, string TempDir) OpenSeededWalDatabase()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
        DbHelper.Exec(conn, "CREATE TABLE wal_crash(id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (1, 'baseline')");
        DbHelper.Query(conn, "PRAGMA wal_checkpoint");
        Assert.Equal("baseline", DbHelper.Scalar(conn, "SELECT name FROM wal_crash WHERE id = 1"));
        return (conn, tempDir);
    }

    private static void InsertWalLoopRows(SatsaviConnection conn, int startId, int count)
    {
        using var insert = conn.CreateCommand();
        insert.CommandText = "INSERT INTO wal_loop VALUES (?1, ?2)";
        insert.Prepare();
        for (int i = 0; i < count; i++)
        {
            int id = startId + i;
            insert.Parameters.Clear();
            insert.Parameters.AddWithValue("?1", id);
            insert.Parameters.AddWithValue("?2", id);
            Assert.Equal(1, insert.ExecuteNonQuery());
        }
    }
}
