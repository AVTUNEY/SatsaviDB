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
            var created = conn.Schema.FindIndex("idx_items_score");
            Assert.NotNull(created);
            Assert.True(created!.RootPage > 0);
            Assert.True(long.Parse(DbHelper.Scalar(conn,
                "SELECT rootpage FROM satsavi_master WHERE name = 'idx_items_score'")!) > 0);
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
        var index = Materialize(reopened, "idx_items_score");
        Assert.Equal(3, index.Entries.Count);
        Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items WHERE score = 10"));
    }

    [Fact]
    public void Reopen_WideCompositeIndexDecodesEveryKey()
    {
        const int keyCount = 40;
        var dbPath = Path.Combine(_tempDir, "wide_index_entries.db");
        string columns = string.Join(", ",
            Enumerable.Range(0, keyCount).Select(static i => $"c{i} INTEGER"));
        string columnNames = string.Join(", ",
            Enumerable.Range(0, keyCount).Select(static i => $"c{i}"));
        string values = string.Join(", ", Enumerable.Range(0, keyCount));

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, $"CREATE TABLE wide_items(id INTEGER PRIMARY KEY, {columns})");
            DbHelper.Exec(conn, $"INSERT INTO wide_items VALUES(1, {values})");
            DbHelper.Exec(conn, $"CREATE INDEX idx_wide_items ON wide_items({columnNames})");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        var index = Materialize(reopened, "idx_wide_items");
        var entry = Assert.Single(index.Entries);
        Assert.Equal(keyCount, entry.Keys.Length);
        for (int i = 0; i < keyCount; i++)
            Assert.Equal(i, entry.Keys[i].I);
        Assert.Equal(1, entry.Rowid);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Reopen_AfterIndexedUpdateAndDelete_DurableIndexContainsOnlyLiveRows()
    {
        var dbPath = Path.Combine(_tempDir, "index_update_delete.db");
        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20)");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");
            DbHelper.Exec(conn, "UPDATE items SET score = 11 WHERE id = 1");
            DbHelper.Exec(conn, "DELETE FROM items WHERE id = 2");
            Assert.Single(Materialize(conn, "idx_items_score").Entries);
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        var index = Materialize(reopened, "idx_items_score");
        Assert.Single(index.Entries);
        Assert.Equal(1, index.Entries[0].Rowid);
        Assert.Equal(11, index.Entries[0].Keys[0].I);
    }

    [Fact]
    public void IndexedMultiRowDelete_RemovesEveryMatchingRow()
    {
        var dbPath = Path.Combine(_tempDir, "index_multi_delete.db");
        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, category INTEGER, value INTEGER)");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_category ON items(category)");
        var streamedOpcodes = DbHelper.Column(conn,
            "EXPLAIN UPDATE items SET value = value + 1 WHERE category = 7", col: 1);
        Assert.DoesNotContain("RowidListAdd", streamedOpcodes);
        Assert.Contains("PatchRecord", streamedOpcodes);
        var stagedOpcodes = DbHelper.Column(conn,
            "EXPLAIN UPDATE items SET category = 8 WHERE category = 7", col: 1);
        Assert.Contains("RowidListAdd", stagedOpcodes);
        var deleteOpcodes = DbHelper.Column(conn,
            "EXPLAIN DELETE FROM items WHERE category = 7", col: 1);
        Assert.Contains("RowidListAdd", deleteOpcodes);
        Assert.Equal(1, deleteOpcodes.Count(opcode => opcode == "OpenIndex"));
        DbHelper.Exec(conn, "BEGIN");
        for (int id = 1; id <= 1000; id++)
            DbHelper.Exec(conn, $"INSERT INTO items VALUES({id}, {id % 10}, {id})");
        DbHelper.Exec(conn, "COMMIT");

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, "UPDATE items SET value = value + 1 WHERE category = 7");
        Assert.Equal("128", DbHelper.Scalar(conn,
            "SELECT value FROM items WHERE id = 127"));
        DbHelper.Exec(conn, "ROLLBACK");
        Assert.Equal("127", DbHelper.Scalar(conn,
            "SELECT value FROM items WHERE id = 127"));

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, """
            WITH c0 AS (SELECT 0), c1 AS (SELECT 1), c2 AS (SELECT 2),
                 c3 AS (SELECT 3), c4 AS (SELECT 4), c5 AS (SELECT 5)
            DELETE FROM items WHERE category = 7
            """);
        Assert.Equal("0", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 7"));
        DbHelper.Exec(conn, "ROLLBACK");
        Assert.Equal("100", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 7"));

        DbHelper.Exec(conn, "DELETE FROM items WHERE category = 7");

        Assert.Equal("0", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 7"));
        Assert.Equal("900", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items"));
        Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void IndexedMultiRowUpdate_ChangingSearchKeyUpdatesEveryMatchingRow()
    {
        var dbPath = Path.Combine(_tempDir, "index_multi_update.db");
        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, category INTEGER, value INTEGER)");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_category ON items(category)");
        DbHelper.Exec(conn, "BEGIN");
        for (int id = 1; id <= 1000; id++)
            DbHelper.Exec(conn, $"INSERT INTO items VALUES({id}, {id % 10}, {id})");
        DbHelper.Exec(conn, "COMMIT");

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, """
            WITH c0 AS (SELECT 0), c1 AS (SELECT 1), c2 AS (SELECT 2),
                 c3 AS (SELECT 3), c4 AS (SELECT 4), c5 AS (SELECT 5)
            UPDATE items SET category = 8 WHERE category = 7
            """);
        Assert.Equal("0", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 7"));
        Assert.Equal("200", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 8"));
        DbHelper.Exec(conn, "ROLLBACK");
        Assert.Equal("100", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 7"));
        Assert.Equal("100", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 8"));

        DbHelper.Exec(conn, "UPDATE items SET category = 8 WHERE category = 7");

        Assert.Equal("0", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 7"));
        Assert.Equal("200", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 8"));
        Assert.Equal("1000", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items"));
        Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void AscendingIndexQueries_ReadPhysicalTree_WhenLogicalEntryMirrorIsEmpty()
    {
        var dbPath = Path.Combine(_tempDir, "native_index_cursor.db");
        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 30, 'thirty')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 10, 'ten')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(3, 20, 'twenty')");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_score_name ON items(score, name)");

        var index = conn.Schema.FindIndex("idx_items_score_name");
        Assert.NotNull(index);
        index!.Entries.Clear();
        index.InvalidateExactKeyCache();

        Assert.Equal("twenty", DbHelper.Scalar(conn,
            "SELECT name FROM items WHERE score = 20"));
        Assert.Equal(new[] { "ten", "twenty", "thirty" }, DbHelper.Column(conn,
            "SELECT name FROM items WHERE score >= 10 AND score <= 30 ORDER BY score"));
        Assert.Equal("2", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE score > 10"));
    }

    [Fact]
    public void DescendingIndexQueries_ReadPhysicalTree_WhenLogicalEntryMirrorIsEmpty()
    {
        var dbPath = Path.Combine(_tempDir, "native_descending_index_cursor.db");
        using var conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, category TEXT, score INTEGER, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 'a', 30, 'a-thirty')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 'a', 10, 'a-ten')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(3, 'a', 20, 'a-twenty')");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(4, 'b', 15, 'b-fifteen')");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_score_desc ON items(score DESC)");
        DbHelper.Exec(conn, "CREATE INDEX idx_items_category_score_desc ON items(category, score DESC)");

        foreach (var indexName in new[] { "idx_items_score_desc", "idx_items_category_score_desc" })
        {
            var index = conn.Schema.FindIndex(indexName);
            Assert.NotNull(index);
            index!.Entries.Clear();
            index.InvalidateExactKeyCache();
        }

        Assert.Equal("a-twenty", DbHelper.Scalar(conn,
            "SELECT name FROM items WHERE score = 20"));
        Assert.Equal(new[] { "a-thirty", "a-twenty", "b-fifteen", "a-ten" }, DbHelper.Column(conn,
            "SELECT name FROM items ORDER BY score DESC"));
        Assert.Equal(new[] { "a-ten", "b-fifteen", "a-twenty", "a-thirty" }, DbHelper.Column(conn,
            "SELECT name FROM items ORDER BY score ASC"));
        Assert.Equal(new[] { "a-twenty", "a-thirty" }, DbHelper.Column(conn,
            "SELECT name FROM items WHERE score >= 20 AND score <= 30 ORDER BY score"));
        Assert.Equal(new[] { "b-fifteen", "a-twenty" }, DbHelper.Column(conn,
            "SELECT name FROM items WHERE score > 10 AND score < 30 ORDER BY score"));
        Assert.Equal(new[] { "a-twenty", "b-fifteen", "a-ten" }, DbHelper.Column(conn,
            "SELECT name FROM items WHERE score <= 20 ORDER BY score DESC"));
        Assert.Equal(new[] { "a-thirty", "a-twenty" }, DbHelper.Column(conn,
            "SELECT name FROM items WHERE score > 15 ORDER BY score DESC"));
        Assert.Equal(new[] { "20", "30" }, DbHelper.Column(conn,
            "SELECT score FROM items WHERE score >= 20 AND score <= 30 ORDER BY score ASC"));
        Assert.Equal(new[] { "30", "20" }, DbHelper.Column(conn,
            "SELECT score FROM items WHERE score >= 20 AND score <= 30 ORDER BY score DESC"));
        Assert.Equal(new[] { "a-thirty", "a-twenty", "a-ten" }, DbHelper.Column(conn,
            "SELECT name FROM items WHERE category = 'a' ORDER BY score DESC"));
        Assert.Equal(new[] { "30", "20", "10" }, DbHelper.Column(conn,
            "SELECT score FROM items WHERE category = 'a' ORDER BY score DESC"));
        Assert.Equal("2", DbHelper.Scalar(conn,
            "SELECT COUNT(*) FROM items WHERE category = 'a' AND score > 10"));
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

        var index = Materialize(conn, "idx_items_score");
        index.Entries.RemoveAt(0);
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
    public void Reopen_AfterExpressionIndex_LoadsDurableEntries()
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
        var index = Materialize(reopened, "idx_lower_name");
        Assert.True(index.RootPage > 0);
        Assert.Equal(2, index.Entries.Count);
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM contacts WHERE lower(name) = 'alice'"));
    }

    [Fact]
    public void Reopen_AfterPartialIndex_LoadsOnlyDurableMatchingEntries()
    {
        var dbPath = Path.Combine(_tempDir, "partial_index_reopen.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, active INTEGER)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10, 1)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20, 0)");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(3, 30, 1)");
            DbHelper.Exec(conn, "CREATE INDEX idx_active_score ON items(score) WHERE active = 1");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        var index = Materialize(reopened, "idx_active_score");
        Assert.True(index.RootPage > 0);
        Assert.Equal(2, index.Entries.Count);
        Assert.Equal("2", DbHelper.Scalar(reopened,
            "SELECT COUNT(*) FROM items WHERE active = 1 AND score >= 10"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Reopen_AfterPersistentIndexRootSplits_LoadsEveryEntry()
    {
        var dbPath = Path.Combine(_tempDir, "split_index_reopen.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER)");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");
            using var tx = conn.BeginTransaction();
            for (int i = 1; i <= 600; i++)
                DbHelper.Exec(conn, $"INSERT INTO items VALUES({i}, {i % 37})");
            tx.Commit();
            Assert.Equal("ok", DbHelper.Scalar(conn, "PRAGMA integrity_check"));
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        var index = Materialize(reopened, "idx_items_score");
        Assert.Equal(600, index.Entries.Count);
        Assert.Equal("17", DbHelper.Scalar(reopened,
            "SELECT COUNT(*) FROM items WHERE score = 5"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Reopen_PersistentIndexOverflowRecord_PreservesLargeKey()
    {
        var dbPath = Path.Combine(_tempDir, "overflow_index_reopen.db");
        string largeKey = new('x', 20_000);

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, value TEXT)");
            using var insert = conn.CreateCommand();
            insert.CommandText = "INSERT INTO items VALUES(1, ?1)";
            insert.Parameters.AddWithValue("?1", largeKey);
            insert.ExecuteNonQuery();
            DbHelper.Exec(conn, "CREATE INDEX idx_items_value ON items(value)");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        var index = Materialize(reopened, "idx_items_value");
        Assert.Single(index.Entries);
        Assert.Equal(20_000, index.Entries[0].Keys[0].N);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void RollbackToSavepoint_ReloadsPersistentIndexCache()
    {
        var dbPath = Path.Combine(_tempDir, "savepoint_index_rollback.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER)");
            DbHelper.Exec(conn, "CREATE INDEX idx_items_score ON items(score)");
            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(1, 10)");
            DbHelper.Exec(conn, "SAVEPOINT changed_index");
            DbHelper.Exec(conn, "UPDATE items SET score = 11 WHERE id = 1");
            DbHelper.Exec(conn, "INSERT INTO items VALUES(2, 20)");
            DbHelper.Exec(conn, "ROLLBACK TO SAVEPOINT changed_index");

            var index = Materialize(conn, "idx_items_score");
            Assert.Single(index.Entries);
            Assert.Equal("1", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items WHERE score = 10"));
            Assert.Equal("0", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items WHERE score IN (11, 20)"));
            DbHelper.Exec(conn, "COMMIT");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM items WHERE score = 10"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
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

        var index = Materialize(conn, "idx_items_code");
        Assert.Single(index.Entries);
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

        var index = Materialize(conn, "idx_items_score");
        Assert.Single(index.Entries);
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

        var index = Materialize(conn, "idx_items_score");
        Assert.Equal(2, index.Entries.Count);
        Assert.Equal("1", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items WHERE score = 20"));
    }

    [Fact]
    public void WalAdvance_NativeIndexQueryDoesNotMaterializeManagedEntries()
    {
        var dbPath = Path.Combine(_tempDir, "lazy_index_rebase.satsavi");
        using var reader = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(reader, "PRAGMA journal_mode=WAL");
        DbHelper.Exec(reader, "CREATE TABLE items(id INTEGER PRIMARY KEY, score INTEGER, code INTEGER)");
        DbHelper.Exec(reader, "INSERT INTO items VALUES(1, 10, 100)");
        DbHelper.Exec(reader, "CREATE INDEX idx_items_score ON items(score)");
        DbHelper.Exec(reader, "CREATE INDEX idx_items_code ON items(code)");

        using (var writer = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(writer, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(writer, "INSERT INTO items VALUES(2, 20, 200)");
        }

        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT id FROM items WHERE id = 2"));
        var score = reader.Schema.FindIndex("idx_items_score")!;
        var code = reader.Schema.FindIndex("idx_items_code")!;
        Assert.False(score.StorageCurrent);
        Assert.False(code.StorageCurrent);

        Assert.Equal("1", DbHelper.Scalar(reader,
            "SELECT COUNT(*) FROM items WHERE score = 20"));
        Assert.False(score.StorageCurrent);
        Assert.False(code.StorageCurrent);
    }

    private static global::SatsaviDB.Compiler.IndexInfo Materialize(
        SatsaviConnection connection, string indexName)
    {
        var index = connection.Schema.FindIndex(indexName);
        Assert.NotNull(index);
        connection.EnsurePersistentIndexCurrent(index!);
        return index;
    }
}
