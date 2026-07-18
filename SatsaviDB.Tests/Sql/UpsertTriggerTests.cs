using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class UpsertReturningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public UpsertReturningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'original')");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void InsertOrIgnoreKeepsExisting()
    {
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t VALUES (1, 'ignored')");
        Assert.Equal("original", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void InsertOrReplaceOverwrites()
    {
        DbHelper.Exec(_conn, "INSERT OR REPLACE INTO t VALUES (1, 'replaced')");
        Assert.Equal("replaced", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void InsertOrIgnoreNewRow()
    {
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t VALUES (2, 'new')");
        Assert.Equal("new", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=2"));
    }

    [Fact]
    public void OnConflictDoUpdateInsertNew()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3, 'first') ON CONFLICT(id) DO UPDATE SET val='upserted'");
        Assert.Equal("first", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=3"));
    }

    [Fact]
    public void OnConflictDoUpdateExisting()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3, 'first') ON CONFLICT(id) DO UPDATE SET val='upserted'");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3, 'second') ON CONFLICT(id) DO UPDATE SET val='upserted'");
        Assert.Equal("upserted", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=3"));
    }

    [Fact]
    public void InsertReturning()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ret (id INTEGER PRIMARY KEY, name TEXT)");
        var rows = new List<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO ret VALUES (10, 'alice') RETURNING name";
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read()) rows.Add(rdr.GetValue(0)?.ToString() ?? "null");
        Assert.Equal(["alice"], rows);
    }
}

public sealed class ExcludedUpsertTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public ExcludedUpsertTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,10)");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Excluded_UsesInsertedValue()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,99) ON CONFLICT(id) DO UPDATE SET val=excluded.val");
        Assert.Equal("99", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void DoUpdateWhere_UpdatesWhenTrue()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,200) ON CONFLICT(id) DO UPDATE SET val=excluded.val WHERE excluded.val > t.val");
        Assert.Equal("200", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void DoUpdateWhere_SkipsWhenFalse()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,5) ON CONFLICT(id) DO UPDATE SET val=excluded.val WHERE excluded.val > t.val");
        Assert.Equal("10", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }
}

public class TriggerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public TriggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE target (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE audit_log (msg TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_after_insert
            AFTER INSERT ON target FOR EACH ROW
            BEGIN INSERT INTO audit_log VALUES ('inserted'); END");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void TriggerFiresOnInsert()
    {
        DbHelper.Exec(_conn, "INSERT INTO target VALUES (1, 'alice')");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM audit_log WHERE msg='inserted'"));
    }

    [Fact]
    public void DroppedTriggerDoesNotFire()
    {
        DbHelper.Exec(_conn, "INSERT INTO target VALUES (1, 'alice')");
        DbHelper.Exec(_conn, "DROP TRIGGER IF EXISTS trg_after_insert");
        DbHelper.Exec(_conn, "INSERT INTO target VALUES (2, 'bob')");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM audit_log WHERE msg='inserted'"));
    }
}

public sealed class RaiseFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public RaiseFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE items(id INT PRIMARY KEY, val INT)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES(1,10)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER chk_val BEFORE INSERT ON items
            BEGIN SELECT RAISE(ABORT,'negative val') WHERE NEW.val < 0; END");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void RaiseAbort_ThrowsOnBadInsert()
    {
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO items VALUES(2,-1)"));
    }

    [Fact]
    public void RaiseAbort_AllowsGoodInsert()
    {
        DbHelper.Exec(_conn, "INSERT INTO items VALUES(2,5)");
        Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT val FROM items WHERE id=2"));
    }
}

public sealed class TriggerWhenClauseTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public TriggerWhenClauseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE items (id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE log (msg TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_when
            AFTER INSERT ON items FOR EACH ROW
            WHEN NEW.val > 10
            BEGIN INSERT INTO log VALUES ('big'); END");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void WhenTrue_TriggerFires()
    {
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, 20)");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM log WHERE msg='big'"));
    }

    [Fact]
    public void WhenFalse_TriggerSkipped()
    {
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, 5)");
        Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM log WHERE msg='big'"));
    }

    [Fact]
    public void WhenMixed_OnlyMatchingRowsLog()
    {
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, 5)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (2, 15)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (3, 3)");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM log WHERE msg='big'"));
    }
}
public sealed class TriggerUpdateOfTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public TriggerUpdateOfTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'x', 'y')");
        DbHelper.Exec(_conn, "CREATE TABLE log (msg TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_col_a
            AFTER UPDATE OF a ON t FOR EACH ROW
            BEGIN INSERT INTO log VALUES ('a_changed'); END");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void UpdateTrackedColumn_TriggerFires()
    {
        DbHelper.Exec(_conn, "UPDATE t SET a = 'new' WHERE id = 1");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM log WHERE msg='a_changed'"));
    }

    [Fact]
    public void UpdateUntrackedColumn_TriggerSkipped()
    {
        DbHelper.Exec(_conn, "UPDATE t SET b = 'new' WHERE id = 1");
        Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM log WHERE msg='a_changed'"));
    }
}

public sealed class TriggerNewOldTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public TriggerNewOldTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'orig')");
        DbHelper.Exec(_conn, "CREATE TABLE log (old_val TEXT, new_val TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_upd
            AFTER UPDATE ON t FOR EACH ROW
            BEGIN INSERT INTO log VALUES (OLD.val, NEW.val); END");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void OldAndNew_CapturedCorrectly()
    {
        DbHelper.Exec(_conn, "UPDATE t SET val = 'updated' WHERE id = 1");
        Assert.Equal("orig", DbHelper.Scalar(_conn, "SELECT old_val FROM log LIMIT 1"));
        Assert.Equal("updated", DbHelper.Scalar(_conn, "SELECT new_val FROM log LIMIT 1"));
    }

    [Fact]
    public void DeleteTrigger_OldRowAvailable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE del_log (old_val TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_del
            AFTER DELETE ON t FOR EACH ROW
            BEGIN INSERT INTO del_log VALUES (OLD.val); END");
        DbHelper.Exec(_conn, "DELETE FROM t WHERE id = 1");
        Assert.Equal("orig", DbHelper.Scalar(_conn, "SELECT old_val FROM del_log LIMIT 1"));
    }
}

public sealed class InsteadOfTriggerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public InsteadOfTriggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE real_t (id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO real_t VALUES (1, 'a'), (2, 'b')");
        DbHelper.Exec(_conn, "CREATE VIEW v AS SELECT id, val FROM real_t");
        DbHelper.Exec(_conn, "CREATE TABLE log (msg TEXT)");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void InsteadOfInsert_FiresAndInsertsToRealTable()
    {
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_ins INSTEAD OF INSERT ON v FOR EACH ROW
            BEGIN INSERT INTO real_t VALUES (NEW.id, NEW.val); END");
        DbHelper.Exec(_conn, "INSERT INTO v VALUES (3, 'c')");
        Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM real_t"));
        Assert.Equal("c", DbHelper.Scalar(_conn, "SELECT val FROM real_t WHERE id=3"));
    }

    [Fact]
    public void InsteadOfDelete_FiresAndDeletesFromRealTable()
    {
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_del INSTEAD OF DELETE ON v FOR EACH ROW
            BEGIN DELETE FROM real_t WHERE id = OLD.id; END");
        DbHelper.Exec(_conn, "DELETE FROM v WHERE id = 1");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM real_t"));
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT id FROM real_t LIMIT 1"));
    }

    [Fact]
    public void InsteadOfUpdate_FiresAndUpdatesRealTable()
    {
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_upd INSTEAD OF UPDATE ON v FOR EACH ROW
            BEGIN UPDATE real_t SET val = NEW.val WHERE id = OLD.id; END");
        DbHelper.Exec(_conn, "UPDATE v SET val = 'changed' WHERE id = 1");
        Assert.Equal("changed", DbHelper.Scalar(_conn, "SELECT val FROM real_t WHERE id=1"));
        Assert.Equal("b", DbHelper.Scalar(_conn, "SELECT val FROM real_t WHERE id=2"));
    }
}

public class TriggerAndForeignKeyBasicTests
{
    [Fact]
    public void TriggerNewOldRows_Works()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var conn = DbHelper.OpenFile(dbPath))
        {
            try
            {
                conn.ExecuteNonQuery(@"
                    CREATE TABLE test_tbl (id INTEGER, val TEXT);
                ");

                conn.ExecuteNonQuery(@"
                    CREATE TRIGGER test_trigger AFTER INSERT ON test_tbl
                    BEGIN
                        SELECT NEW.id, NEW.val;
                    END;
                ");

                conn.ExecuteNonQuery("INSERT INTO test_tbl VALUES (1, 'hello')");

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM test_tbl";
                    using (var reader = cmd.ExecuteReader())
                    {
                        Assert.True(reader.Read());
                        Assert.Equal(1, reader.GetInt32(0));
                        Assert.Equal("hello", reader.GetString(1));
                    }
                }
            }
            finally
            {
                DbHelper.DeleteDirectoryRecursive(tempDir);
            }
        }
    }

    [Fact]
    public void SimpleForeignKey_Works()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var conn = DbHelper.OpenFile(dbPath))
        {
            try
            {
                conn.ExecuteNonQuery("PRAGMA foreign_keys = ON");

                conn.ExecuteNonQuery(@"
                    CREATE TABLE parent (id INTEGER PRIMARY KEY);
                ");

                conn.ExecuteNonQuery(@"
                    CREATE TABLE child (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id));
                ");

                conn.ExecuteNonQuery("INSERT INTO parent VALUES (1)");
                conn.ExecuteNonQuery("INSERT INTO child VALUES (10, 1)");

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM child WHERE parent_id = 1";
                    var result = cmd.ExecuteScalar();
                    Assert.Equal(1L, result);
                }
            }
            finally
            {
                DbHelper.DeleteDirectoryRecursive(tempDir);
            }
        }
    }

    [Fact]
    public void MultipleTriggers_AllFiring()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var conn = DbHelper.OpenFile(dbPath))
        {
            try
            {
                conn.ExecuteNonQuery(@"
                    CREATE TABLE tbl (id INTEGER, val TEXT);
                ");

                for (int i = 0; i < 3; i++)
                {
                    conn.ExecuteNonQuery($@"
                        CREATE TRIGGER trigger_{i} AFTER INSERT ON tbl
                        BEGIN
                            SELECT NEW.id;
                        END;
                    ");
                }

                for (int i = 0; i < 5; i++)
                    conn.ExecuteNonQuery($"INSERT INTO tbl VALUES ({i}, 'val{i}')");

                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM tbl";
                    var result = cmd.ExecuteScalar();
                    Assert.Equal(5L, result);
                }
            }
            finally
            {
                DbHelper.DeleteDirectoryRecursive(tempDir);
            }
        }
    }
}

public sealed class TriggerWhenRaiseTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public TriggerWhenRaiseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_guard BEFORE INSERT ON t FOR EACH ROW
            WHEN NEW.val < 0
            BEGIN SELECT RAISE(ABORT, 'negative not allowed'); END");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void NegativeValue_Raises()
    {
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, -5)"));
    }

    [Fact]
    public void PositiveValue_Inserts()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 5)");
        Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }
}
