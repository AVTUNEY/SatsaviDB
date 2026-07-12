using System;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FreeSpaceReclamationTests
{
    [Fact]
    public void RepeatedLargeUpdates_ReusesCellSpaceWithoutGrowingPageCount()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE churn(id INTEGER PRIMARY KEY, payload TEXT)");
            UpsertPayload(conn, 1, MakePayload(2_800, 'a'));
            var initialPageCount = PageCount(conn);

            for (int i = 0; i < 40; i++)
                UpsertPayload(conn, 1, MakePayload(i % 2 == 0 ? 2_900 : 1_100, (char)('b' + (i % 20))));

            Assert.Equal(initialPageCount, PageCount(conn));
            Assert.Equal("1", DbHelper.Scalar(conn, "SELECT count(*) FROM churn"));
            Assert.Equal("1100", DbHelper.Scalar(conn, "SELECT length(payload) FROM churn WHERE id = 1"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void DeleteThenInsertSameSizedRows_ReusesExistingPageSpace()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE reuse_rows(id INTEGER PRIMARY KEY, payload TEXT)");
            for (int i = 1; i <= 3; i++)
                InsertPayload(conn, "reuse_rows", i, MakePayload(900, (char)('a' + i)));

            var initialPageCount = PageCount(conn);
            DbHelper.Exec(conn, "DELETE FROM reuse_rows WHERE id = 2");
            InsertPayload(conn, "reuse_rows", 4, MakePayload(900, 'z'));

            Assert.Equal(initialPageCount, PageCount(conn));
            Assert.Equal("3", DbHelper.Scalar(conn, "SELECT count(*) FROM reuse_rows"));
            Assert.Equal("900", DbHelper.Scalar(conn, "SELECT length(payload) FROM reuse_rows WHERE id = 4"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void FreelistCount_CurrentlyReportsZeroUntilPageFreelistExists()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE free_probe(id INTEGER PRIMARY KEY, payload TEXT)");
            for (int i = 1; i <= 10; i++)
                InsertPayload(conn, "free_probe", i, MakePayload(500, (char)('a' + i)));

            DbHelper.Exec(conn, "DELETE FROM free_probe WHERE id > 5");

            Assert.Equal("0", DbHelper.Scalar(conn, "PRAGMA freelist_count"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private static void InsertPayload(SatsaviConnection conn, string table, int id, string payload)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"INSERT INTO {table} VALUES (?1, ?2)";
        cmd.Parameters.AddWithValue("?1", id);
        cmd.Parameters.AddWithValue("?2", payload);
        cmd.ExecuteNonQuery();
    }

    private static void UpsertPayload(SatsaviConnection conn, int id, string payload)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO churn VALUES (?1, ?2)";
        cmd.Parameters.AddWithValue("?1", id);
        cmd.Parameters.AddWithValue("?2", payload);
        cmd.ExecuteNonQuery();
    }

    private static int PageCount(SatsaviConnection conn)
        => int.Parse(DbHelper.Scalar(conn, "PRAGMA page_count")!);

    private static string MakePayload(int length, char marker)
    {
        var chars = new char[length];
        Array.Fill(chars, marker);
        chars[0] = 'S';
        chars[^1] = 'E';
        return new string(chars);
    }
}
