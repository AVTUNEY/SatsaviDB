using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SchemaCorruptionTests : IDisposable
{
    private readonly string _tempDir;

    public SchemaCorruptionTests()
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
    public void Reopen_WithValidTableSchema_LoadsTable()
    {
        var dbPath = Path.Combine(_tempDir, "valid_schema.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO users VALUES(1, 'Alice')");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.Equal("Alice", DbHelper.Scalar(reopened, "SELECT name FROM users WHERE id = 1"));
    }

    [Fact]
    public void Reopen_WithMalformedTableSchemaRow_FailsClosed()
    {
        var dbPath = Path.Combine(_tempDir, "bad_schema.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "PRAGMA writable_schema = ON");
            DbHelper.Exec(conn, "UPDATE satsavi_master SET sql = 'CREATE TABLE users(' WHERE type = 'table' AND name = 'users'");
        }

        var ex = Assert.Throws<SatsaviException>(() =>
        {
            using var _ = DbHelper.OpenFile(dbPath);
        });
        Assert.Equal((int)ResultCode.Corrupt, ex.SatsaviErrorCode);
    }

    [Fact]
    public void Reopen_WithInvalidTableRootPage_FailsClosed()
    {
        var dbPath = Path.Combine(_tempDir, "bad_root_page.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "PRAGMA writable_schema = ON");
            DbHelper.Exec(conn, "UPDATE satsavi_master SET rootpage = 0 WHERE type = 'table' AND name = 'users'");
        }

        var ex = Assert.Throws<SatsaviException>(() =>
        {
            using var _ = DbHelper.OpenFile(dbPath);
        });
        Assert.Equal((int)ResultCode.Corrupt, ex.SatsaviErrorCode);
    }

    [Fact]
    public void Reopen_WithDuplicateTableSchemaRows_FailsClosed()
    {
        var dbPath = Path.Combine(_tempDir, "duplicate_schema.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "PRAGMA writable_schema = ON");
            DbHelper.Exec(conn, "INSERT INTO satsavi_master(type, name, tbl_name, rootpage, sql) VALUES('table', 'users', 'users', 2, 'CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)')");
        }

        var ex = Assert.Throws<SatsaviException>(() =>
        {
            using var _ = DbHelper.OpenFile(dbPath);
        });
        Assert.Equal((int)ResultCode.Corrupt, ex.SatsaviErrorCode);
    }

    [Fact]
    public void Reopen_WithUnknownSchemaObjectType_IgnoresRowIntentionally()
    {
        var dbPath = Path.Combine(_tempDir, "unknown_schema_type.db");

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            DbHelper.Exec(conn, "CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO users VALUES(1, 'Alice')");
            DbHelper.Exec(conn, "PRAGMA writable_schema = ON");
            DbHelper.Exec(conn, "INSERT INTO satsavi_master(type, name, tbl_name, rootpage, sql) VALUES('unknown_object', 'mystery', 'mystery', 0, 'CREATE UNKNOWN mystery')");
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        Assert.Equal("Alice", DbHelper.Scalar(reopened, "SELECT name FROM users WHERE id = 1"));
    }

    [Fact]
    public void Reopen_WithManyPersistedTables_LoadsAllTableSchemas()
    {
        var dbPath = Path.Combine(_tempDir, "many_tables.db");
        const int tableCount = 64;

        using (var conn = DbHelper.OpenFile(dbPath))
        {
            for (var i = 0; i < tableCount; i++)
            {
                DbHelper.Exec(conn, $"CREATE TABLE schema_t_{i}(id INTEGER PRIMARY KEY, value TEXT)");
                DbHelper.Exec(conn, $"INSERT INTO schema_t_{i} VALUES(1, 'v{i}')");
            }
        }

        using var reopened = DbHelper.OpenFile(dbPath);
        for (var i = 0; i < tableCount; i++)
            Assert.Equal($"v{i}", DbHelper.Scalar(reopened, $"SELECT value FROM schema_t_{i} WHERE id = 1"));
    }

    [Fact]
    public void Reopen_AfterCrashDuringCatalogTableInsert_DoesNotExposePartialTable()
    {
        var dbPath = Path.Combine(_tempDir, "catalog_create_crash.db");
        SatsaviConnection? conn = null;
        SatsaviConnection? reopened = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "CREATE TABLE pending_schema(id INTEGER PRIMARY KEY, value TEXT)"));
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Throws<SatsaviException>(() => DbHelper.Scalar(reopened, "SELECT COUNT(*) FROM pending_schema"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            reopened?.Dispose();
            try { conn?.Dispose(); }
            catch { }
        }
    }

    [Fact]
    public void Reopen_AfterCrashDuringCatalogTableDelete_PreservesExistingTable()
    {
        var dbPath = Path.Combine(_tempDir, "catalog_drop_crash.db");
        SatsaviConnection? conn = null;
        SatsaviConnection? reopened = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "CREATE TABLE stable_schema(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(conn, "INSERT INTO stable_schema VALUES(1, 'stable')");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "DROP TABLE stable_schema"));
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("stable", DbHelper.Scalar(reopened, "SELECT value FROM stable_schema WHERE id = 1"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            reopened?.Dispose();
            try { conn?.Dispose(); }
            catch { }
        }
    }

    [Fact]
    public void Reopen_AfterCrashDuringCatalogRowUpdate_PreservesOriginalSchema()
    {
        var dbPath = Path.Combine(_tempDir, "catalog_update_crash.db");
        SatsaviConnection? conn = null;
        SatsaviConnection? reopened = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "CREATE TABLE users(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO users VALUES(1, 'Alice')");
            DbHelper.Exec(conn, "PRAGMA writable_schema = ON");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "UPDATE satsavi_master SET sql = 'CREATE TABLE users(' WHERE type = 'table' AND name = 'users'"));
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            reopened = DbHelper.OpenFile(dbPath);
            Assert.Equal("Alice", DbHelper.Scalar(reopened, "SELECT name FROM users WHERE id = 1"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            reopened?.Dispose();
            try { conn?.Dispose(); }
            catch { }
        }
    }
}
