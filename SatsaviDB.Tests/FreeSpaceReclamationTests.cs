using System;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FreeSpaceReclamationTests
{
    [Fact]
    public void SequentialInserts_KeepCompletedLeafPagesDense()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn,
                "CREATE TABLE dense_rows(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(conn, "BEGIN");
            using (var command = conn.CreateCommand())
            {
                command.CommandText =
                    "INSERT INTO dense_rows(id, payload) VALUES (?1, ?2)";
                command.Prepare();
                for (int i = 1; i <= 5_000; i++)
                {
                    command.Parameters.Clear();
                    command.Parameters.AddWithValue("?1", i);
                    command.Parameters.AddWithValue("?2",
                        "payload-0000000000000000000000000000000000000000");
                    command.ExecuteNonQuery();
                }
            }
            DbHelper.Exec(conn, "COMMIT");

            Assert.InRange(PageCount(conn), 1, 80);
            Assert.Equal("5000", DbHelper.Scalar(conn,
                "SELECT count(*) FROM dense_rows"));
            Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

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
    public void DeletingSmallRows_ReclaimsNowEmptyLeafPages()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE free_probe(id INTEGER PRIMARY KEY, payload TEXT)");
            for (int i = 1; i <= 10; i++)
                InsertPayload(conn, "free_probe", i, MakePayload(500, (char)('a' + i)));

            DbHelper.Exec(conn, "DELETE FROM free_probe WHERE id > 5");

            Assert.True(int.Parse(DbHelper.Scalar(conn,
                "PRAGMA freelist_count")!) > 0);
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void DeletedOverflowPages_ArePersistedAndReusedAfterReopen()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(conn,
                "CREATE TABLE overflow_reuse(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, "overflow_reuse", 1, MakePayload(24_000, 'a'));
            int allocatedPages = PageCount(conn);

            DbHelper.Exec(conn, "DELETE FROM overflow_reuse WHERE id = 1");
            int freedPages = int.Parse(
                DbHelper.Scalar(conn, "PRAGMA freelist_count")!);
            Assert.True(freedPages >= 5);
            conn.Dispose();

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            Assert.Equal(freedPages, int.Parse(
                DbHelper.Scalar(reopened, "PRAGMA freelist_count")!));
            InsertPayload(reopened, "overflow_reuse", 2,
                MakePayload(24_000, 'b'));

            Assert.Equal(allocatedPages, PageCount(reopened));
            Assert.Equal("24000", DbHelper.Scalar(reopened,
                "SELECT length(payload) FROM overflow_reuse WHERE id = 2"));
            Assert.Equal("ok", DbHelper.Scalar(reopened,
                "PRAGMA integrity_check"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RollbackDelete_RestoresOverflowChainAndFreelist()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn,
                "CREATE TABLE overflow_rollback(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertPayload(conn, "overflow_rollback", 1,
                MakePayload(16_000, 'r'));

            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "DELETE FROM overflow_rollback WHERE id = 1");
            Assert.True(int.Parse(DbHelper.Scalar(conn,
                "PRAGMA freelist_count")!) > 0);
            DbHelper.Exec(conn, "ROLLBACK");

            Assert.Equal("0", DbHelper.Scalar(conn, "PRAGMA freelist_count"));
            Assert.Equal("16000", DbHelper.Scalar(conn,
                "SELECT length(payload) FROM overflow_rollback WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void DeleteAllSmallRows_ReclaimsLeafPagesAndReusesThemAfterReopen()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(tempDir, "test.satsavi");

        try
        {
            DbHelper.Exec(conn,
                "CREATE TABLE leaf_reuse(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(conn,
                "CREATE INDEX leaf_reuse_payload ON leaf_reuse(payload)");
            InsertMany(conn, "leaf_reuse", 4_000, 120);
            int allocatedPages = PageCount(conn);

            DbHelper.Exec(conn, "DELETE FROM leaf_reuse");
            int freedPages = int.Parse(
                DbHelper.Scalar(conn, "PRAGMA freelist_count")!);
            Assert.True(freedPages > 20);
            Assert.Equal("0", DbHelper.Scalar(conn,
                "SELECT count(*) FROM leaf_reuse"));
            Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
            conn.Dispose();

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            Assert.Equal(freedPages, int.Parse(
                DbHelper.Scalar(reopened, "PRAGMA freelist_count")!));
            InsertMany(reopened, "leaf_reuse", 4_000, 120);

            Assert.InRange(PageCount(reopened), 1, allocatedPages);
            Assert.Equal("4000", DbHelper.Scalar(reopened,
                "SELECT count(*) FROM leaf_reuse"));
            Assert.Equal("4000", DbHelper.Scalar(reopened,
                $"SELECT count(*) FROM leaf_reuse WHERE payload = '{MakePayload(120, 'x')}'"));
            Assert.Equal("ok", DbHelper.Scalar(reopened,
                "PRAGMA integrity_check"));
        }
        finally
        {
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RollbackDeleteAllSmallRows_RestoresTreeAndFreelist()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();

        try
        {
            DbHelper.Exec(conn,
                "CREATE TABLE leaf_rollback(id INTEGER PRIMARY KEY, payload TEXT)");
            InsertMany(conn, "leaf_rollback", 2_000, 100);

            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "DELETE FROM leaf_rollback");
            Assert.True(int.Parse(DbHelper.Scalar(conn,
                "PRAGMA freelist_count")!) > 0);
            DbHelper.Exec(conn, "ROLLBACK");

            Assert.Equal("0", DbHelper.Scalar(conn, "PRAGMA freelist_count"));
            Assert.Equal("2000", DbHelper.Scalar(conn,
                "SELECT count(*) FROM leaf_rollback"));
            Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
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

    private static void InsertMany(
        SatsaviConnection conn, string table, int count, int payloadLength)
    {
        DbHelper.Exec(conn, "BEGIN");
        using var command = conn.CreateCommand();
        command.CommandText = $"INSERT INTO {table} VALUES (?1, ?2)";
        command.Prepare();
        string payload = MakePayload(payloadLength, 'x');
        for (int i = 1; i <= count; i++)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("?1", i);
            command.Parameters.AddWithValue("?2", payload);
            command.ExecuteNonQuery();
        }
        DbHelper.Exec(conn, "COMMIT");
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
