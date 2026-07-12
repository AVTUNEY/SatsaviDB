using System;
using System.Buffers.Binary;
using System.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class StorageRecoveryTests
{
    [Fact]
    public void Open_ReplaysHotRollbackJournal()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        string journalPath = dbPath + "-journal";

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE recovery_users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO recovery_users VALUES (1, 'Alice')");
            conn.Dispose();

            uint pageSize = DbHeader.DefaultPageSize;
            byte[] originalPage = new byte[pageSize];
            using (var db = File.OpenRead(dbPath))
            {
                int read = db.Read(originalPage, 0, originalPage.Length);
                Assert.Equal(originalPage.Length, read);
            }

            WriteSinglePageJournal(journalPath, originalPage, pageNo: 1, dbSize: (uint)(new FileInfo(dbPath).Length / pageSize), pageSize);

            using (var db = File.Open(dbPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                byte[] zeroPage = new byte[pageSize];
                db.Write(zeroPage, 0, zeroPage.Length);
                db.Flush(flushToDisk: true);
            }

            using var recovered = DbHelper.OpenFile(dbPath);
            Assert.Equal("Alice", DbHelper.Scalar(recovered, "SELECT name FROM recovery_users WHERE id = 1"));
            Assert.False(File.Exists(journalPath));
        }
        finally
        {
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData("bad-magic")]
    [InlineData("bad-checksum")]
    [InlineData("truncated-record")]
    [InlineData("bad-page-size")]
    [InlineData("short-header")]
    public void Open_WithCorruptRollbackJournal_FailsClosed(string corruption)
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        string journalPath = dbPath + "-journal";

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE corrupt_journal(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO corrupt_journal VALUES (1, 'Alice')");
            conn.Dispose();

            uint pageSize = DbHeader.DefaultPageSize;
            byte[] originalPage = new byte[pageSize];
            using (var db = File.OpenRead(dbPath))
            {
                int read = db.Read(originalPage, 0, originalPage.Length);
                Assert.Equal(originalPage.Length, read);
            }

            WriteSinglePageJournal(journalPath, originalPage, pageNo: 1, dbSize: (uint)(new FileInfo(dbPath).Length / pageSize), pageSize);
            CorruptJournal(journalPath, corruption, pageSize);

            using var recovered = DbHelper.OpenFile(dbPath);
            Assert.Throws<global::SatsaviDB.SatsaviException>(() =>
                DbHelper.Scalar(recovered, "SELECT name FROM corrupt_journal WHERE id = 1"));
            Assert.True(File.Exists(journalPath));
        }
        finally
        {
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private static void WriteSinglePageJournal(
        string path,
        byte[] page,
        uint pageNo,
        uint dbSize,
        uint pageSize)
    {
        int recordSize = 4 + (int)pageSize + 4;
        byte[] journal = new byte[JournalHeader.Size + recordSize];

        JournalHeader.Magic.AsSpan().CopyTo(journal);
        BinaryPrimitives.WriteInt32BigEndian(journal.AsSpan(JournalHeader.NRecOffset), 1);
        BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(JournalHeader.DbSizeOffset), dbSize);
        BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(JournalHeader.SectorSizeOffset), 512);
        BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(JournalHeader.PageSizeOffset), pageSize);

        int recordOffset = JournalHeader.Size;
        BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(recordOffset), pageNo);
        page.AsSpan(0, (int)pageSize).CopyTo(journal.AsSpan(recordOffset + 4));
        BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(recordOffset + 4 + (int)pageSize), Checksum(page));

        File.WriteAllBytes(path, journal);
    }

    private static void CorruptJournal(string path, string corruption, uint pageSize)
    {
        byte[] journal = File.ReadAllBytes(path);
        switch (corruption)
        {
            case "bad-magic":
                journal[0] ^= 0xff;
                File.WriteAllBytes(path, journal);
                break;
            case "bad-checksum":
                journal[JournalHeader.Size + 4 + (int)pageSize] ^= 0xff;
                File.WriteAllBytes(path, journal);
                break;
            case "truncated-record":
                File.WriteAllBytes(path, journal.AsSpan(0, journal.Length - 1).ToArray());
                break;
            case "bad-page-size":
                BinaryPrimitives.WriteUInt32BigEndian(journal.AsSpan(JournalHeader.PageSizeOffset), 123);
                File.WriteAllBytes(path, journal);
                break;
            case "short-header":
                File.WriteAllBytes(path, journal.AsSpan(0, JournalHeader.Size - 1).ToArray());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(corruption), corruption, null);
        }
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint checksum = 0;
        for (int i = 0; i < data.Length; i++)
            checksum += data[i];
        return checksum;
    }
}
