using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class InsertSelectTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public InsertSelectTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'Alice', 30)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (2, 'Bob', 25)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (3, 'Charlie', 35)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (4, 'Diana', 28)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (5, 'Eve', 22)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void SelectIdColumn()
        => Assert.Equal(["1", "2", "3", "4", "5"], DbHelper.Column(_conn, "SELECT id FROM users"));

    [Fact]
    public void SelectNameColumn()
        => Assert.Equal(["Alice", "Bob", "Charlie", "Diana", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users"));

    [Fact]
    public void SelectAgeColumn()
        => Assert.Equal(["30", "25", "35", "28", "22"], DbHelper.Column(_conn, "SELECT age FROM users"));

    [Fact]
    public void ExprUpperName()
        => Assert.Equal(["ALICE", "BOB", "CHARLIE", "DIANA", "EVE"], DbHelper.Column(_conn, "SELECT upper(name) FROM users"));

    [Fact]
    public void ExprAgePlusOne()
        => Assert.Equal(["31", "26", "36", "29", "23"], DbHelper.Column(_conn, "SELECT age+1 FROM users"));

    [Fact]
    public void ExprLengthName()
        => Assert.Equal(["5", "3", "7", "5", "3"], DbHelper.Column(_conn, "SELECT length(name) FROM users"));

    [Fact] public void AggCount() => Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT count(*) FROM users"));
    [Fact] public void AggSum() => Assert.Equal("140", DbHelper.Scalar(_conn, "SELECT sum(age) FROM users"));
    [Fact] public void AggAvg() => Assert.Equal("28.0", DbHelper.Scalar(_conn, "SELECT avg(age) FROM users"));
    [Fact] public void AggMin() => Assert.Equal("22", DbHelper.Scalar(_conn, "SELECT min(age) FROM users"));
    [Fact] public void AggMax() => Assert.Equal("35", DbHelper.Scalar(_conn, "SELECT max(age) FROM users"));
    [Fact]
    public void AggFilterCount()
        => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT count(*) FILTER (WHERE age >= 28) FROM users"));
    [Fact]
    public void AggFilterSum()
        => Assert.Equal("93", DbHelper.Scalar(_conn, "SELECT sum(age) FILTER (WHERE age >= 28) FROM users"));
    [Fact]
    public void AggFilterMultiCol()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT count(*), count(*) FILTER (WHERE age >= 28) FROM users";
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("5", rdr.GetValue(0)?.ToString());
        Assert.Equal("3", rdr.GetValue(1)?.ToString());
    }

    [Fact]
    public void AggFilterWithGroupBy()
    {
        DbHelper.Exec(_conn, "CREATE TABLE scores (team TEXT, pts INT)");
        DbHelper.Exec(_conn, "INSERT INTO scores VALUES ('A',10),('A',20),('A',5),('B',15),('B',30)");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT team, sum(pts), sum(pts) FILTER (WHERE pts >= 15) FROM scores GROUP BY team ORDER BY team";
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("A", rdr.GetValue(0)?.ToString());
        Assert.Equal("35", rdr.GetValue(1)?.ToString());
        Assert.Equal("20", rdr.GetValue(2)?.ToString());
        Assert.True(rdr.Read());
        Assert.Equal("B", rdr.GetValue(0)?.ToString());
        Assert.Equal("45", rdr.GetValue(1)?.ToString());
        Assert.Equal("45", rdr.GetValue(2)?.ToString());
    }

    [Fact]
    public void AggFilterNoneMatch_ReturnsZeroOrNull()
    {
        Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT count(*) FILTER (WHERE age > 1000) FROM users"));
        var sumVal = DbHelper.Scalar(_conn, "SELECT sum(age) FILTER (WHERE age > 1000) FROM users");
        Assert.True(sumVal == null || sumVal == "" || sumVal == "0");
    }

    [Fact]
    public void WhereEquality()
        => Assert.Equal(["Charlie"], DbHelper.Column(_conn, "SELECT name FROM users WHERE id = 3"));

    [Fact]
    public void WhereGreaterThan()
        => Assert.Equal(["Alice", "Charlie", "Diana"], DbHelper.Column(_conn, "SELECT name FROM users WHERE age > 25"));

    [Fact]
    public void WhereBetween()
        => Assert.Equal(["Alice", "Bob", "Diana"], DbHelper.Column(_conn, "SELECT name FROM users WHERE age BETWEEN 25 AND 30"));

    [Fact]
    public void WhereCountFiltered()
        => Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT count(*) FROM users WHERE age > 25"));

    [Fact]
    public void LimitTwo()
        => Assert.Equal(["Alice", "Bob"], DbHelper.Column(_conn, "SELECT name FROM users LIMIT 2"));

    [Fact]
    public void LimitOffset()
        => Assert.Equal(["Charlie", "Diana", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users LIMIT 3 OFFSET 2"));

    [Fact]
    public void OffsetOnly()
        => Assert.Equal(["Eve"], DbHelper.Column(_conn, "SELECT name FROM users LIMIT 10 OFFSET 4"));

    [Fact]
    public void LimitZero()
        => Assert.Empty(DbHelper.Column(_conn, "SELECT name FROM users LIMIT 0"));

    [Fact]
    public void OrderByAgeAsc()
        => Assert.Equal(["Eve", "Bob", "Diana", "Alice", "Charlie"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY age"));

    [Fact]
    public void OrderByAgeDesc()
        => Assert.Equal(["Charlie", "Alice", "Diana", "Bob", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY age DESC"));

    [Fact]
    public void OrderByName()
        => Assert.Equal(["Alice", "Bob", "Charlie", "Diana", "Eve"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY name"));

    [Fact]
    public void OrderByWithLimit()
        => Assert.Equal(["Eve", "Bob", "Diana"], DbHelper.Column(_conn, "SELECT name FROM users ORDER BY age LIMIT 3"));

    [Fact]
    public void BindSingleParam()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM users WHERE id = ?1";
        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = 3 });
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("Charlie", rdr.GetValue(0)?.ToString());
    }

    [Fact]
    public void BindRangeParams()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM users WHERE age > ?1 AND age < ?2";
        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = 24 });
        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = 32 });
        var rows = new List<string>();
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read()) rows.Add(rdr.GetValue(0)?.ToString() ?? "");
        Assert.Equal(["Alice", "Bob", "Diana"], rows);
    }

    [Fact]
    public void InsertSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE nums (v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO nums SELECT age FROM users WHERE age > 28");
        Assert.Equal(["30", "35"], DbHelper.Column(_conn, "SELECT v FROM nums"));
    }

    [Fact]
    public void CteBasic()
        => Assert.Equal(["Bob", "Eve"],
            DbHelper.Column(_conn, "WITH young AS (SELECT name FROM users WHERE age < 28) SELECT name FROM young"));
}

public sealed class WithCteUpdateDeleteTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public WithCteUpdateDeleteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,'a'),(2,'b'),(3,'c'),(4,'d')");
        DbHelper.Exec(_conn, "CREATE TABLE ids (id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO ids VALUES (2),(4)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void WithDeleteInSubquery()
    {
        DbHelper.Exec(_conn, "WITH to_del AS (SELECT id FROM ids) DELETE FROM t WHERE id IN (SELECT id FROM to_del)");
        Assert.Equal(["1", "3"], DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id"));
    }

    [Fact]
    public void WithUpdateInSubquery()
    {
        DbHelper.Exec(_conn, "WITH targets AS (SELECT id FROM ids) UPDATE t SET val = 'X' WHERE id IN (SELECT id FROM targets)");
        Assert.Equal(["a", "X", "c", "X"], DbHelper.Column(_conn, "SELECT val FROM t ORDER BY id"));
    }

    [Fact]
    public void WithUpdateScalarSubquery()
    {
        DbHelper.Exec(_conn, "CREATE TABLE extras (id INTEGER, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO extras VALUES (1,'one'),(2,'two')");

        DbHelper.Exec(_conn, "WITH src AS (SELECT id, label FROM extras) UPDATE t SET val = src.label FROM src WHERE src.id = t.id AND t.id <= 2");
        Assert.Equal(["one", "two", "c", "d"], DbHelper.Column(_conn, "SELECT val FROM t ORDER BY id"));
    }

    [Fact]
    public void WithMultipleCtes()
    {
        DbHelper.Exec(_conn, "WITH a AS (SELECT id FROM t WHERE id <= 2), b AS (SELECT id FROM a WHERE id = 1) DELETE FROM t WHERE id IN (SELECT id FROM b)");
        Assert.Equal(["2", "3", "4"], DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id"));
    }

    [Fact]
    public void WithInsertSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE copy (id INTEGER, val TEXT)");
        DbHelper.Exec(_conn, "WITH src AS (SELECT id, val FROM t WHERE id <= 2) INSERT INTO copy SELECT id, val FROM src");
        Assert.Equal(["1", "2"], DbHelper.Column(_conn, "SELECT id FROM copy ORDER BY id"));
    }
}

public sealed class DmlEdgeCaseTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public DmlEdgeCaseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER, name TEXT, score REAL)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,'Alice',9.5),(2,'Bob',7.0),(3,'Charlie',8.5),(4,'Diana',6.0)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void MultiRowInsert()
    {
        DbHelper.Exec(_conn, "CREATE TABLE nums (v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO nums VALUES (10),(20),(30)");
        Assert.Equal(["10", "20", "30"], DbHelper.Column(_conn, "SELECT v FROM nums ORDER BY v"));
    }

    [Fact]
    public void InsertDefaultValues()
    {
        DbHelper.Exec(_conn, "CREATE TABLE defaults (id INTEGER, name TEXT DEFAULT 'anon', score REAL DEFAULT 0.0)");
        DbHelper.Exec(_conn, "INSERT INTO defaults DEFAULT VALUES");
        var rows = DbHelper.Query(_conn, "SELECT name, score FROM defaults");
        Assert.Single(rows);
        Assert.Equal("anon", rows[0][0]);
        Assert.Equal("0.0", rows[0][1]);
    }

    [Fact]
    public void InsertOrIgnore()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (1,'Alice')");
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO u VALUES (1,'Bob')");
        Assert.Equal("Alice", DbHelper.Scalar(_conn, "SELECT name FROM u WHERE id=1"));
    }

    [Fact]
    public void InsertOrReplace()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (1,'Alice')");
        DbHelper.Exec(_conn, "INSERT OR REPLACE INTO u VALUES (1,'Bob')");
        Assert.Equal("Bob", DbHelper.Scalar(_conn, "SELECT name FROM u WHERE id=1"));
    }

    [Fact]
    public void UpsertDoNothing()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (1,'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (1,'Bob') ON CONFLICT DO NOTHING");
        Assert.Equal("Alice", DbHelper.Scalar(_conn, "SELECT name FROM u WHERE id=1"));
    }

    [Fact]
    public void UpsertDoUpdate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u (id INTEGER PRIMARY KEY, cnt INTEGER DEFAULT 0)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (1,1)");
        DbHelper.Exec(_conn, "INSERT INTO u(id,cnt) VALUES (1,1) ON CONFLICT(id) DO UPDATE SET cnt = cnt + 1");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT cnt FROM u WHERE id=1"));
    }

    [Fact]
    public void UpdateOrderByLimit()
    {
        DbHelper.Exec(_conn, "UPDATE t SET score = 0.0 WHERE id IN (SELECT id FROM t ORDER BY score ASC LIMIT 2)");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT count(*) FROM t WHERE score = 0.0"));
    }

    [Fact]
    public void DeleteOrderByLimit()
    {
        DbHelper.Exec(_conn, "DELETE FROM t WHERE id IN (SELECT id FROM t ORDER BY score DESC LIMIT 2)");
        Assert.Equal(["2", "4"], DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id"));
    }

    [Fact]
    public void InsertReturning()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ret (id INTEGER, name TEXT)");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO ret VALUES (99,'Test') RETURNING id, name";
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("99", rdr.GetValue(0)?.ToString());
        Assert.Equal("Test", rdr.GetValue(1)?.ToString());
    }

    [Fact]
    public void UpdateReturning()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE t SET score = 10.0 WHERE id = 1 RETURNING id, score";
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("1", rdr.GetValue(0)?.ToString());
        Assert.Equal(10.0, rdr.GetDouble(1));
    }

    [Fact]
    public void DeleteReturning()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM t WHERE id = 3 RETURNING name";
        using var rdr = cmd.ExecuteReader();
        Assert.True(rdr.Read());
        Assert.Equal("Charlie", rdr.GetValue(0)?.ToString());
    }

    [Fact]
    public void UpdatePrimaryKeyEqualityFastPath_PreservesRowAndAffectedCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE fast_update (id INTEGER PRIMARY KEY, amount INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO fast_update VALUES (1,10,'a'),(2,20,'b')");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE fast_update SET amount = amount + 5 WHERE id = 1";
        Assert.Equal(1, cmd.ExecuteNonQuery());

        Assert.Equal("15", DbHelper.Scalar(_conn, "SELECT amount FROM fast_update WHERE id = 1"));
        Assert.Equal("a", DbHelper.Scalar(_conn, "SELECT name FROM fast_update WHERE id = 1"));
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT count(*) FROM fast_update"));
    }

    [Fact]
    public void DeletePrimaryKeyEqualityFastPath_PreservesAffectedCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE fast_delete (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO fast_delete VALUES (1,10),(2,20)");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM fast_delete WHERE id = 1";
        Assert.Equal(1, cmd.ExecuteNonQuery());

        Assert.Equal(["2"], DbHelper.Column(_conn, "SELECT id FROM fast_delete ORDER BY id"));
    }

    [Fact]
    public void DeletePrimaryKeyEquality_WithTriggerKeepsGeneralPath()
    {
        DbHelper.Exec(_conn, "CREATE TABLE trigger_delete (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE trigger_log (old_amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO trigger_delete VALUES (1,10)");
        DbHelper.Exec(_conn, "CREATE TRIGGER trg_delete BEFORE DELETE ON trigger_delete BEGIN INSERT INTO trigger_log VALUES (OLD.amount); END");

        DbHelper.Exec(_conn, "DELETE FROM trigger_delete WHERE id = 1");

        Assert.Equal("10", DbHelper.Scalar(_conn, "SELECT old_amount FROM trigger_log"));
    }

    [Fact]
    public void UpdatePrimaryKeyEquality_WithSecondaryIndexKeepsIndexConsistent()
    {
        DbHelper.Exec(_conn, "CREATE TABLE indexed_update (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_indexed_update_category ON indexed_update(category)");
        DbHelper.Exec(_conn, "INSERT INTO indexed_update VALUES (1,7,10)");

        DbHelper.Exec(_conn, "UPDATE indexed_update SET amount = amount + 1 WHERE id = 1");

        Assert.Equal("11", DbHelper.Scalar(_conn, "SELECT amount FROM indexed_update WHERE category = 7"));
        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void UpdateIdentityAssignment_DoesNotRewriteUnchangedSecondaryIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE identity_update (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_identity_update_category ON identity_update(category)");
        DbHelper.Exec(_conn, "INSERT INTO identity_update VALUES (1,7,10),(2,7,20),(3,8,30)");

        var explainRows = DbHelper.Query(_conn,
            "EXPLAIN UPDATE identity_update SET category = category, amount = amount + 1 WHERE category = 7");
        Assert.DoesNotContain(explainRows, row => row.Any(value =>
            value?.ToString() is "IdxDelete" or "IdxInsert"));

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE identity_update SET category = category, amount = amount + 1 WHERE category = 7";
        Assert.Equal(2, cmd.ExecuteNonQuery());

        Assert.Equal(["11", "21"], DbHelper.Column(_conn,
            "SELECT amount FROM identity_update WHERE category = 7 ORDER BY id"));
        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void UpdateIdentityAssignment_StillRunsUpdateTriggers()
    {
        DbHelper.Exec(_conn, "CREATE TABLE identity_trigger_update (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_identity_trigger_category ON identity_trigger_update(category)");
        DbHelper.Exec(_conn, "CREATE TABLE identity_trigger_log (id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO identity_trigger_update VALUES (1,7)");
        DbHelper.Exec(_conn, "CREATE TRIGGER trg_identity_update AFTER UPDATE ON identity_trigger_update BEGIN INSERT INTO identity_trigger_log VALUES (NEW.id); END");

        DbHelper.Exec(_conn,
            "UPDATE identity_trigger_update SET category = category WHERE category = 7");

        Assert.Equal("1", DbHelper.Scalar(_conn,
            "SELECT count(*) FROM identity_trigger_log"));
        Assert.Equal("7", DbHelper.Scalar(_conn,
            "SELECT category FROM identity_trigger_update WHERE id = 1"));
        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void DeletePrimaryKeyRange_SeeksAndMaterializesRowidsBeforeDelete()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pkdel (id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pkdel VALUES (1,'a'),(2,'b'),(3,'c'),(4,'d'),(5,'e')");

        DbHelper.Exec(_conn, "DELETE FROM pkdel WHERE id > 3");
        Assert.Equal(["1", "2", "3"], DbHelper.Column(_conn, "SELECT id FROM pkdel ORDER BY id"));

        var explainRows = DbHelper.Query(_conn, "EXPLAIN DELETE FROM pkdel WHERE id > 3");
        Assert.Contains(explainRows, row => row.Any(c => c?.ToString() == "SeekGT" || c?.ToString() == "SeekGE"));
        Assert.Contains(explainRows, row => row.Any(c => c?.ToString() == "RowidListAdd"));
        Assert.Contains(explainRows, row => row.Any(c => c?.ToString() == "RowidListRead"));
        Assert.Contains(explainRows, row => row.Any(c => c?.ToString() == "SeekRowid"));
    }

    [Fact]
    public void DeletePrimaryKeyRange_AppliesUntrackedResidualPredicate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE residual_delete (id INTEGER PRIMARY KEY, value INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO residual_delete VALUES (10000,1),(10001,2),(10002,3)");

        DbHelper.Exec(_conn, "DELETE FROM residual_delete WHERE id >= 10000 AND (id % 7) = 5");

        Assert.Equal(["10000", "10002"],
            DbHelper.Column(_conn, "SELECT id FROM residual_delete ORDER BY id"));
    }

    [Fact]
    public void UpdatePrimaryKeyRange_AppliesUntrackedResidualPredicate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE residual_update (id INTEGER PRIMARY KEY, value INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO residual_update VALUES (10000,1),(10001,2),(10002,3)");

        DbHelper.Exec(_conn,
            "UPDATE residual_update SET value = value + 100 WHERE id >= 10000 AND (id % 7) = 5");

        Assert.Equal(["1", "102", "3"],
            DbHelper.Column(_conn, "SELECT value FROM residual_update ORDER BY id"));
    }

    [Fact]
    public void DeletePrimaryKeyRange_AfterBulkInsertWithIndexes_DoesNotCorruptCursor()
    {
        const int rowCount = 1_000;
        const int highId = 10_000;

        DbHelper.Exec(_conn, "CREATE TABLE range_products (id INTEGER PRIMARY KEY, price REAL)");
        DbHelper.Exec(_conn, "CREATE TABLE range_orders (id INTEGER PRIMARY KEY, customer_id INTEGER, product_id INTEGER, total REAL)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_range_orders_customer ON range_orders(customer_id)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_range_orders_product ON range_orders(product_id)");

        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= rowCount; i++)
        {
            DbHelper.Exec(_conn, $"INSERT INTO range_products VALUES ({i}, {i * 1.25})");
            DbHelper.Exec(_conn, $"INSERT INTO range_orders VALUES ({i}, {i % 100}, {i}, {i * 2.5})");
        }
        DbHelper.Exec(_conn, "COMMIT");

        DbHelper.Exec(_conn, $"DELETE FROM range_orders WHERE id > {highId}");
        Assert.Equal(rowCount.ToString(), DbHelper.Scalar(_conn, "SELECT count(*) FROM range_orders"));

        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 500; i++)
            DbHelper.Exec(_conn, $"INSERT INTO range_orders VALUES ({highId + i}, {i % 100}, {i}, {i * 3.75})");
        DbHelper.Exec(_conn, "COMMIT");

        Assert.Equal((rowCount + 500).ToString(), DbHelper.Scalar(_conn, "SELECT count(*) FROM range_orders"));
        Assert.Equal("500", DbHelper.Scalar(_conn, $"SELECT count(*) FROM range_orders WHERE id > {highId}"));
        Assert.Equal("500", DbHelper.Scalar(_conn, $"SELECT count(*) FROM range_orders WHERE rowid > {highId}"));

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = $"DELETE FROM range_orders WHERE id > {highId}";
            cmd.ExecuteNonQuery();
        }

        Assert.Equal("0", DbHelper.Scalar(_conn, $"SELECT count(*) FROM range_orders WHERE id > {highId} AND 1 = 1"));
        Assert.Equal(rowCount.ToString(), DbHelper.Scalar(_conn, "SELECT count(*) FROM range_orders"));
    }

    [Fact]
    public void GeneratedRowidCache_InvalidatesAfterDelete()
    {
        DbHelper.Exec(_conn, "CREATE TABLE rowid_cache (v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO rowid_cache VALUES ('a')");
        DbHelper.Exec(_conn, "INSERT INTO rowid_cache VALUES ('b')");
        Assert.Equal(["1", "2"], DbHelper.Column(_conn, "SELECT rowid FROM rowid_cache ORDER BY rowid"));

        DbHelper.Exec(_conn, "DELETE FROM rowid_cache");
        DbHelper.Exec(_conn, "INSERT INTO rowid_cache VALUES ('c')");

        Assert.Equal(["1"], DbHelper.Column(_conn, "SELECT rowid FROM rowid_cache"));
    }

    [Fact]
    public void UpdateFrom()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bonus (id INTEGER, extra REAL)");
        DbHelper.Exec(_conn, "INSERT INTO bonus VALUES (1, 1.0),(2, 2.0)");
        DbHelper.Exec(_conn, "UPDATE t SET score = t.score + bonus.extra FROM bonus WHERE t.id = bonus.id");
        Assert.Equal("10.5", DbHelper.Scalar(_conn, "SELECT score FROM t WHERE id=1"));
        Assert.Equal("9.0", DbHelper.Scalar(_conn, "SELECT score FROM t WHERE id=2"));
    }
}
