using System;
using System.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class LargeRecordOverflowTests
{
    [Fact]
    public void LargeText_InsertReadReopen_PreservesPayload()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? reopened = null;

        try
        {
            var payload = MakePayload(20_000, 'a');
            DbHelper.Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, 1, payload);
            AssertPayload(conn, 1, payload);
            conn.Dispose();

            reopened = DbHelper.OpenFile(dbPath);
            AssertPayload(reopened, 1, payload);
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
    public void LargeText_RollbackUpdate_RestoresOriginalPayload()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            var original = MakePayload(18_000, 'b');
            var updated = MakePayload(24_000, 'c');
            DbHelper.Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, 1, original);

            DbHelper.Exec(conn, "BEGIN");
            UpdatePayload(conn, 1, updated);
            AssertPayload(conn, 1, updated);
            DbHelper.Exec(conn, "ROLLBACK");

            AssertPayload(conn, 1, original);
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void LargeText_DeleteRollback_RestoresPayload()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            var payload = MakePayload(18_000, 'd');
            DbHelper.Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, 1, payload);

            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "DELETE FROM large_records WHERE id = 1");
            Assert.Null(DbHelper.Scalar(conn, "SELECT payload FROM large_records WHERE id = 1"));
            DbHelper.Exec(conn, "ROLLBACK");

            AssertPayload(conn, 1, payload);
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void MixedSmallLargeRows_ReopenPreservesRowsAfterSplits()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? reopened = null;

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
            for (int i = 1; i <= 40; i++)
            {
                var payload = i % 7 == 0 ? MakePayload(12_000 + i, (char)('a' + (i % 20))) : $"small-{i}";
                InsertPayload(conn, i, payload);
            }

            conn.Dispose();
            reopened = DbHelper.OpenFile(dbPath);

            for (int i = 1; i <= 40; i++)
            {
                var expected = i % 7 == 0 ? MakePayload(12_000 + i, (char)('a' + (i % 20))) : $"small-{i}";
                AssertPayload(reopened, i, expected);
            }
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
    public void WalMode_LargeTextReopen_PreservesUncheckpointedPayload()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? reopened = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            var payload = MakePayload(20_000, 'w');
            DbHelper.Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, 1, payload);
            conn.Dispose();

            reopened = DbHelper.OpenFile(dbPath);
            AssertPayload(reopened, 1, payload);
        }
        finally
        {
            reopened?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData((int)PagerCrashPoint.AfterDatabasePageWrite)]
    [InlineData((int)PagerCrashPoint.BeforeJournalDelete)]
    public void Reopen_AfterCrashDuringLargeInsert_RollsBackUncommittedOverflowPayload(int crashPointValue)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            var baseline = MakePayload(12_000, 'q');
            var pending = MakePayload(24_000, 'r');
            DbHelper.Exec(conn, "CREATE TABLE large_records(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, 1, baseline);
            conn.Dispose();

            conn = DbHelper.OpenFile(dbPath);
            PagerCrashInjection.Configure(point => point == crashPoint);
            var ex = Assert.Throws<PagerCrashInjectionException>(() => InsertPayload(conn, 2, pending));
            Assert.Equal(crashPoint, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);
            AssertPayload(recovered, 1, baseline);
            Assert.Null(DbHelper.Scalar(recovered, "SELECT payload FROM large_records WHERE id = 2"));
            Assert.False(File.Exists(dbPath + "-journal"));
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

    private static string MakePayload(int length, char marker)
    {
        var chars = new char[length];
        Array.Fill(chars, marker);
        chars[0] = 'S';
        chars[^1] = 'E';
        return new string(chars);
    }

    private static void InsertPayload(SatsaviConnection conn, int id, string payload)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO large_records VALUES (?1, ?2)";
        cmd.Parameters.AddWithValue("?1", id);
        cmd.Parameters.AddWithValue("?2", payload);
        cmd.ExecuteNonQuery();
    }

    private static void UpdatePayload(SatsaviConnection conn, int id, string payload)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE large_records SET payload = ?1 WHERE id = ?2";
        cmd.Parameters.AddWithValue("?1", payload);
        cmd.Parameters.AddWithValue("?2", id);
        cmd.ExecuteNonQuery();
    }

    private static void AssertPayload(SatsaviConnection conn, int id, string expected)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT payload FROM large_records WHERE id = ?1";
        cmd.Parameters.AddWithValue("?1", id);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(expected, reader.GetString(0));
        Assert.False(reader.Read());
    }
}
