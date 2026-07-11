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
        string dbPath = Path.Combine(tempDir, "test.db");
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

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint checksum = 0;
        for (int i = 0; i < data.Length; i++)
            checksum += data[i];
        return checksum;
    }
}
