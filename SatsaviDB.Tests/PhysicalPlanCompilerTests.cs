using System;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PhysicalPlanCompilerTests : IDisposable
{
    private readonly SatsaviConnection _conn = DbHelper.OpenMemory();

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SimpleTableProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_users (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_users VALUES (1, 'Alice', 30)");
        DbHelper.Exec(_conn, "INSERT INTO physical_users VALUES (2, 'Bob', 41)");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_users");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "Alice" }, rows[0]);
        Assert.Equal(new[] { "2", "Bob" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_users");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
    }

    [Fact]
    public void SimpleFilteredTableProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filter (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filter VALUES (1, 'Alice', 30)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filter VALUES (2, 'Bob', 41)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filter VALUES (3, 'Cara', 19)");

        var rows = DbHelper.Query(_conn, "SELECT name FROM physical_filter WHERE age > 30");

        Assert.Single(rows);
        Assert.Equal(new[] { "Bob" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name FROM physical_filter WHERE age > 30");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void RowidSeekProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_fallback (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_fallback VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_fallback VALUES (2, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT name FROM physical_fallback WHERE id = 2");

        Assert.Single(rows);
        Assert.Equal(new[] { "Bob" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name FROM physical_fallback WHERE id = 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "Rewind");
    }

    [Fact]
    public void RowidSeekProjection_EvaluatesResidualWherePredicate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_rowid_residual (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_residual VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_residual VALUES (2, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT name FROM physical_rowid_residual WHERE id = 2 AND name = 'Alice'");

        Assert.Empty(rows);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name FROM physical_rowid_residual WHERE id = 2 AND name = 'Alice'");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "NotExists");
        Assert.Contains(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void RowidRangeProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_rowid_range (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range VALUES (3, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range VALUES (4, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_rowid_range WHERE id >= 2 AND id < 4");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);
        Assert.Equal(new[] { "3", "Cara" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_rowid_range WHERE id >= 2 AND id < 4");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "Ge");
        Assert.Contains(explain, r => r[1] == "Next");
        Assert.DoesNotContain(explain, r => r[1] == "Rewind");
    }

    [Fact]
    public void RowidRangeProjection_EvaluatesResidualWherePredicate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_rowid_range_residual (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_residual VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_residual VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_residual VALUES (3, 'Cara')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_rowid_range_residual WHERE id >= 1 AND id <= 3 AND name = 'Bob'");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_rowid_range_residual WHERE id >= 1 AND id <= 3 AND name = 'Bob'");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void IndexSeekProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_seek (id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_seek_category ON physical_index_seek(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_seek VALUES (1, 3, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_seek VALUES (2, 7, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_seek VALUES (3, 7, 'Cara')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_seek WHERE category = 7");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);
        Assert.Equal(new[] { "3", "Cara" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_seek WHERE category = 7");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "IdxRowid");
        Assert.Contains(explain, r => r[1] == "NotExists");
    }

    [Fact]
    public void IndexSeekProjection_EvaluatesResidualWherePredicate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_seek_residual (id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_seek_residual_category ON physical_index_seek_residual(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_seek_residual VALUES (1, 7, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_seek_residual VALUES (2, 7, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_seek_residual WHERE category = 7 AND name = 'Bob'");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_seek_residual WHERE category = 7 AND name = 'Bob'");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void IndexRangeProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_range (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_range_age ON physical_index_range(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range VALUES (1, 18, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range VALUES (2, 25, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range VALUES (3, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range VALUES (4, 70, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_range WHERE age >= 20 AND age < 65");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);
        Assert.Equal(new[] { "3", "Cara" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_range WHERE age >= 20 AND age < 65");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "IdxRowid");
        Assert.Contains(explain, r => r[1] == "NotExists");
    }

    [Fact]
    public void IndexRangeProjection_UsesCompositeEqualityPrefix()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_range_composite (id INTEGER PRIMARY KEY, tenant_id INTEGER, kind TEXT, created_at INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_range_composite ON physical_index_range_composite(tenant_id, kind, created_at)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_composite VALUES (1, 7, 'login', 90)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_composite VALUES (2, 7, 'login', 120)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_composite VALUES (3, 7, 'logout', 130)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_composite VALUES (4, 8, 'login', 140)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_composite VALUES (5, 7, 'login', 220)");

        var rows = DbHelper.Query(_conn, "SELECT id, created_at FROM physical_index_range_composite WHERE tenant_id = 7 AND kind = 'login' AND created_at >= 100 AND created_at < 200");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "120" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, created_at FROM physical_index_range_composite WHERE tenant_id = 7 AND kind = 'login' AND created_at >= 100 AND created_at < 200");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
    }

    [Fact]
    public void IndexScanProjection_UsesIndexOrderThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_scan (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_scan_age ON physical_index_scan(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_scan ORDER BY age");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "2", "Alice" }, rows[0]);
        Assert.Equal(new[] { "3", "Bob" }, rows[1]);
        Assert.Equal(new[] { "1", "Cara" }, rows[2]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_scan ORDER BY age");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "Rewind");
        Assert.Contains(explain, r => r[1] == "IdxRowid");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
    }

    [Fact]
    public void DuplicateProjection_FallsBackToLegacySelectCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_duplicate (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_duplicate VALUES (1, 'Alice')");

        var rows = DbHelper.Query(_conn, "SELECT name, name FROM physical_duplicate");

        Assert.Single(rows);
        Assert.Equal(new[] { "Alice", "Alice" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name, name FROM physical_duplicate");

        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SCopy");
    }
}
