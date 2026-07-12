using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PageCacheTinyCacheDatabaseTests : IDisposable
{
    private readonly string _tempDir;

    public PageCacheTinyCacheDatabaseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void RollbackJournal_TinyCache_PreservesCommittedRowsAfterReopen(int cachePages)
    {
        var dbPath = Path.Combine(_tempDir, $"rollback_{cachePages}.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, $"PRAGMA cache_size = {cachePages}");
            DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
            DbHelper.Exec(conn, "BEGIN");
            for (int i = 1; i <= 160; i++)
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({i}, 'row-{i}-abcdefghijklmnopqrstuvwxyz')");
            DbHelper.Exec(conn, "UPDATE t SET v = 'updated' WHERE id % 17 = 0");
            DbHelper.Exec(conn, "DELETE FROM t WHERE id % 19 = 0");
            DbHelper.Exec(conn, "COMMIT");

            Assert.Equal("152", DbHelper.Scalar(conn, "SELECT count(*) FROM t"));
            Assert.Equal("updated", DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = 34"));
            Assert.False(File.Exists(dbPath + "-journal"));
        }

        using (var reopened = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(reopened, $"PRAGMA cache_size = {cachePages}");
            Assert.Equal("152", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
            Assert.Equal("updated", DbHelper.Scalar(reopened, "SELECT v FROM t WHERE id = 34"));
            Assert.Equal("row-41-abcdefghijklmnopqrstuvwxyz", DbHelper.Scalar(reopened, "SELECT v FROM t WHERE id = 41"));
        }
    }

    [Fact]
    public void Wal_TinyCache_PreservesCommittedRowsAfterReopen()
    {
        var dbPath = Path.Combine(_tempDir, "wal.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "PRAGMA journal_mode = WAL");
            DbHelper.Exec(conn, "PRAGMA cache_size = 2");
            DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
            DbHelper.Exec(conn, "BEGIN");
            for (int i = 1; i <= 160; i++)
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({i}, 'row-{i}-abcdefghijklmnopqrstuvwxyz')");
            DbHelper.Exec(conn, "UPDATE t SET v = 'wal-updated' WHERE id % 23 = 0");
            DbHelper.Exec(conn, "DELETE FROM t WHERE id % 29 = 0");
            DbHelper.Exec(conn, "COMMIT");

            Assert.Equal("155", DbHelper.Scalar(conn, "SELECT count(*) FROM t"));
            Assert.Equal("wal-updated", DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = 46"));
        }

        using (var reopened = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(reopened, "PRAGMA journal_mode = WAL");
            DbHelper.Exec(reopened, "PRAGMA cache_size = 2");
            Assert.Equal("155", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
            Assert.Equal("wal-updated", DbHelper.Scalar(reopened, "SELECT v FROM t WHERE id = 46"));
            Assert.Equal("row-47-abcdefghijklmnopqrstuvwxyz", DbHelper.Scalar(reopened, "SELECT v FROM t WHERE id = 47"));
        }
    }

    [Fact]
    public void RollbackJournal_TinyCache_RollsBackActiveDirtyTransactionOnClose()
    {
        var dbPath = Path.Combine(_tempDir, "rollback_active.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "PRAGMA cache_size = 1");
            DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
            DbHelper.Exec(conn, "INSERT INTO t VALUES(1, 'committed')");
            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "UPDATE t SET v = 'uncommitted' WHERE id = 1");
            for (int i = 2; i <= 80; i++)
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({i}, 'uncommitted-{i}')");

            Assert.Equal("80", DbHelper.Scalar(conn, "SELECT count(*) FROM t"));
        }

        using (var reopened = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(reopened, "PRAGMA cache_size = 1");
            Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
            Assert.Equal("committed", DbHelper.Scalar(reopened, "SELECT v FROM t WHERE id = 1"));
        }
    }

    [Fact]
    public void RollbackJournal_TinyCache_RepeatedWriteReopenCyclesPreserveState()
    {
        var dbPath = Path.Combine(_tempDir, "rollback_cycles.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "PRAGMA cache_size = 2");
            DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
            DbHelper.Exec(conn, "BEGIN");
            for (int i = 1; i <= 120; i++)
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({i}, {i})");
            DbHelper.Exec(conn, "COMMIT");
        }

        for (int cycle = 1; cycle <= 8; cycle++)
        {
            using (var conn = DbHelper.OpenFile(dbPath))
            {
                DbHelper.Exec(conn, "PRAGMA cache_size = 2");
                DbHelper.Exec(conn, "BEGIN");
                DbHelper.Exec(conn, $"UPDATE t SET v = v + {cycle} WHERE id % 7 = 0");
                DbHelper.Exec(conn, $"DELETE FROM t WHERE id = {cycle}");
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({200 + cycle}, {cycle * 100})");
                DbHelper.Exec(conn, "COMMIT");
            }

            using (var reopened = DbHelper.OpenFile(dbPath))
            {
                DbHelper.Exec(reopened, "PRAGMA cache_size = 2");
                Assert.Equal("120", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
                Assert.Equal((cycle * 100).ToString(), DbHelper.Scalar(reopened, $"SELECT v FROM t WHERE id = {200 + cycle}"));
                Assert.Null(DbHelper.Scalar(reopened, $"SELECT v FROM t WHERE id = {cycle}"));
            }
        }
    }

    [Fact]
    public void RollbackJournal_TinyCache_RandomizedUpdateReopenCyclesPreserveModel()
    {
        var dbPath = Path.Combine(_tempDir, "rollback_random.db");
        var expected = new Dictionary<int, int>();
        var random = new Random(1729);

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "PRAGMA cache_size = 2");
            DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
            DbHelper.Exec(conn, "BEGIN");
            for (int i = 1; i <= 64; i++)
            {
                expected[i] = i * 10;
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({i}, {expected[i]})");
            }
            DbHelper.Exec(conn, "COMMIT");
        }

        for (int cycle = 0; cycle < 12; cycle++)
        {
            var readIds = new int[8];
            using (var conn = DbHelper.OpenFile(dbPath))
            {
                DbHelper.Exec(conn, "PRAGMA cache_size = 2");
                DbHelper.Exec(conn, "BEGIN");
                for (int step = 0; step < 20; step++)
                {
                    int id = random.Next(1, 65);
                    int value = cycle * 1000 + step;
                    expected[id] = value;
                    DbHelper.Exec(conn, $"UPDATE t SET v = {value} WHERE id = {id}");
                    if (step < readIds.Length)
                        readIds[step] = random.Next(1, 65);
                }

                foreach (var id in readIds)
                    Assert.Equal(expected[id].ToString(), DbHelper.Scalar(conn, $"SELECT v FROM t WHERE id = {id}"));

                DbHelper.Exec(conn, "COMMIT");
            }

            using (var reopened = DbHelper.OpenFile(dbPath))
            {
                DbHelper.Exec(reopened, "PRAGMA cache_size = 2");
                Assert.Equal(expected.Count.ToString(), DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));

                foreach (var id in new[] { 1, 7, 16, 32, 48, 64 })
                    Assert.Equal(expected[id].ToString(), DbHelper.Scalar(reopened, $"SELECT v FROM t WHERE id = {id}"));
            }
        }
    }
}
