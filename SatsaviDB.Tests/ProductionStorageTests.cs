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
}
