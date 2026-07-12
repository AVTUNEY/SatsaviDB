using Xunit;
using SatsaviDB.Storage;

namespace SatsaviDB.Tests;

public sealed class SecondaryIndexPersistenceTests : IDisposable
{
    private readonly string _tempDir;

    public SecondaryIndexPersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Reopen_AfterCreateIndex_ReconstructsIndexMetadata()
    {
        var dbPath = Path.Combine(_tempDir, "index_metadata.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");
            Assert.NotNull(conn.Schema.FindIndex("idx_items_score"));
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.NotNull(reopened.Schema.FindIndex("idx_items_score"));
    }

    [Fact]
    public void Reopen_AfterCreateIndex_IndexEntriesMatchTableRows()
    {
        var dbPath = Path.Combine(_tempDir, "index_entries.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(3, 10, 'three')");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        var index = reopened.Schema.FindIndex("idx_items_score");
        Assert.NotNull(index);
        Assert.Equal(3, index!.Entries.Count);
        Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items WHERE score = 10"));
    }

    [Fact]
    public void IntegrityCheck_WithConsistentIndex_ReturnsOk()
    {
        var dbPath = Path.Combine(_tempDir, "index_integrity_ok.db");

        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

        Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void IntegrityCheck_WithMissingIndexEntry_ReportsMismatch()
    {
        var dbPath = Path.Combine(_tempDir, "index_integrity_missing.db");

        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

        var index = conn.Schema.FindIndex("idx_items_score");
        Assert.NotNull(index);
        index!.Entries.RemoveAt(0);
        index.InvalidateExactKeyCache();

        var result = DbHelper.Scalar(conn, "PRAGMA integrity_check");
        Assert.Contains("idx_items_score", result);
        Assert.Contains("entry count mismatch", result);
    }

    [Fact]
    public void Reopen_AfterCrashBeforeJournalDelete_RollsBackIndexedTransaction()
    {
        var dbPath = Path.Combine(_tempDir, "index_crash_rollback.db");
        SatsaviConnection? conn = null;
        SatsaviConnection? reopened = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(3, 30, 'three')");
            DbHelper.Exec(conn, "UPDATE items SET score = 11 WHERE id = 1");
            DbHelper.Exec(conn, "DELETE FROM items WHERE id = 2");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(conn, "COMMIT"));
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();
            conn = null;

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items"));
            Assert.Equal("10", DbHelper.Scalar(reopened, "SELECT score FROM items WHERE id = 1"));
            Assert.Equal("20", DbHelper.Scalar(reopened, "SELECT score FROM items WHERE id = 2"));
            Assert.Null(DbHelper.Scalar(reopened, "SELECT score FROM items WHERE id = 3"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            reopened?.Dispose();
            conn?.Dispose();
        }
    }

    [Fact]
    public void Reopen_AfterCrashAfterJournalDelete_PreservesIndexedTransaction()
    {
        var dbPath = Path.Combine(_tempDir, "index_crash_commit.db");
        SatsaviConnection? conn = null;
        SatsaviConnection? reopened = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(3, 30, 'three')");
            DbHelper.Exec(conn, "UPDATE items SET score = 11 WHERE id = 1");
            DbHelper.Exec(conn, "DELETE FROM items WHERE id = 2");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterJournalDelete);
            Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(conn, "COMMIT"));
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();
            conn = null;

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items"));
            Assert.Equal("11", DbHelper.Scalar(reopened, "SELECT score FROM items WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(reopened, "SELECT score FROM items WHERE id = 2"));
            Assert.Equal("30", DbHelper.Scalar(reopened, "SELECT score FROM items WHERE id = 3"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            reopened?.Dispose();
            conn?.Dispose();
        }
    }

    [Fact]
    public void RandomIndexedMutations_PreserveIndexConsistencyAcrossReopen()
    {
        var dbPath = Path.Combine(_tempDir, "index_random_mutations.db");
        var model = new Dictionary<int, int>();
        var rng = new Random(1729);

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

            for (int step = 0; step < 120; step++)
            {
                int id = rng.Next(1, 50);
                int op = rng.Next(3);
                if (op == 0 || !model.ContainsKey(id))
                {
                    int score = rng.Next(1, 20);
                    DbHelper.Exec(conn, $"INSERT OR REPLACE INTO items VALUES({id}, {score}, 'name-{id}')");
                    model[id] = score;
                }
                else if (op == 1)
                {
                    int score = rng.Next(1, 20);
                    DbHelper.Exec(conn, $"UPDATE items SET score = {score} WHERE id = {id}");
                    model[id] = score;
                }
                else
                {
                    DbHelper.Exec(conn, $"DELETE FROM items WHERE id = {id}");
                    model.Remove(id);
                }

                if (step % 17 == 0)
                    Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
            }

            Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.Equal(model.Count.ToString(), DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items"));
        foreach (var pair in model)
            Assert.Equal(pair.Value.ToString(), DbHelper.Scalar(reopened, $"SELECT score FROM items WHERE id = {pair.Key}"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Reopen_AfterDropIndex_DoesNotReconstructIndex()
    {
        var dbPath = Path.Combine(_tempDir, "index_drop.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");
            DbHelper.Exec(conn, "DROP INDEX idx_items_score");
            Assert.Null(conn.Schema.FindIndex("idx_items_score"));
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.Null(reopened.Schema.FindIndex("idx_items_score"));
    }

    [Fact]
    public void Reopen_AfterCreateUniqueIndex_RejectsDuplicateInsert()
    {
        var dbPath = Path.Combine(_tempDir, "unique_index_reopen.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, code TEXT)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 'A')");
            DbHelper.Exec(conn, "CREATE UNIQUE INDEX idx_items_code ON items(code)");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.NotNull(reopened.Schema.FindIndex("idx_items_code"));
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(reopened, "INSERT INTO items VALUES(2, 'A')"));
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items WHERE code = 'A'"));
    }

    [Fact]
    public void Reopen_AfterExpressionIndex_DoesNotLoadEmptyIndex()
    {
        var dbPath = Path.Combine(_tempDir, "expression_index_reopen.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE contacts(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO contacts VALUES(1, 'Alice')");
            DbHelper.Exec(conn, "INSERT INTO contacts VALUES(2, 'BOB')");
            DbHelper.Exec(conn, "CREATE INDEX idx_lower_name ON contacts(lower(name))");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.Null(reopened.Schema.FindIndex("idx_lower_name"));
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM contacts WHERE lower(name) = 'alice'"));
    }

    [Fact]
    public void Rollback_AfterUniqueIndexViolation_PreservesIndexEntries()
    {
        var dbPath = Path.Combine(_tempDir, "unique_index_rollback.db");

        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, code TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 'A')");
        DbHelper.Exec(conn, "CREATE UNIQUE INDEX idx_items_code ON items(code)");

        DbHelper.Exec(conn, "BEGIN");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 'A')"));
        DbHelper.Exec(conn, "ROLLBACK");

        var index = conn.Schema.FindIndex("idx_items_code");
        Assert.NotNull(index);
        Assert.Single(index!.Entries);
        Assert.Equal("1", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items WHERE code = 'A'"));
    }

    [Fact]
    public void Rollback_AfterIndexedInsert_RemovesIndexEntry()
    {
        var dbPath = Path.Combine(_tempDir, "index_insert_rollback.db");

        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
        DbHelper.Exec(conn, "ROLLBACK");

        var index = conn.Schema.FindIndex("idx_items_score");
        Assert.NotNull(index);
        Assert.Single(index!.Entries);
        Assert.Equal("0", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items WHERE score = 20"));
    }

    [Fact]
    public void Rollback_AfterIndexedDelete_RestoresIndexEntry()
    {
        var dbPath = Path.Combine(_tempDir, "index_delete_rollback.db");

        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 'one')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 'two')");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, "DELETE FROM items WHERE id = 2");
        DbHelper.Exec(conn, "ROLLBACK");

        var index = conn.Schema.FindIndex("idx_items_score");
        Assert.NotNull(index);
        Assert.Equal(2, index!.Entries.Count);
        Assert.Equal("1", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items WHERE score = 20"));
    }
}
