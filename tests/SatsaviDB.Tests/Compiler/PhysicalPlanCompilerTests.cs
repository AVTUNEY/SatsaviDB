using System;
using System.Collections.Generic;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PhysicalPlanCompilerTests : IDisposable
{
    private readonly SatsaviConnection _conn = DbHelper.OpenTemporaryFile();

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
        Assert.Contains(explain, r => r[1] is "IfNot" or "LeInt");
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
        Assert.Contains(explain, r => r[1] is "IfNot" or "Ne");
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
        Assert.Contains(explain, r => r[1] is "IfNot" or "Ne");
    }

    [Fact]
    public void RowidRangeDescendingOrder_StreamsReverseWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_rowid_range_desc (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_desc VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_desc VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_desc VALUES (3, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_desc VALUES (4, 'Drew')");
        DbHelper.Exec(_conn, "INSERT INTO physical_rowid_range_desc VALUES (5, 'Evan')");

        var rows = DbHelper.Query(_conn,
            "SELECT id, name FROM physical_rowid_range_desc WHERE id > 1 AND id < 5 ORDER BY id DESC LIMIT 3");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "4", "Drew" }, rows[0]);
        Assert.Equal(new[] { "3", "Cara" }, rows[1]);
        Assert.Equal(new[] { "2", "Bob" }, rows[2]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, name FROM physical_rowid_range_desc WHERE id > 1 AND id < 5 ORDER BY id DESC LIMIT 3");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SeekLT");
        Assert.Contains(explain, r => r[1] == "Le");
        Assert.Contains(explain, r => r[1] == "Prev");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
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
    public void IndexIsNullProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_is_null (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_is_null_age ON physical_index_is_null(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null VALUES (1, NULL, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null VALUES (2, 30, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null VALUES (3, NULL, 'Cara')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_is_null WHERE age IS NULL");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r[0] == "1" && r[1] == "Alice");
        Assert.Contains(rows, r => r[0] == "3" && r[1] == "Cara");

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_is_null WHERE age IS NULL");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "Rewind");
        Assert.Contains(explain, r => r[1] == "IdxGT");
    }

    [Fact]
    public void IndexIsNullRowidProjection_UsesFusedIndexResult()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_is_null_rowid (id INTEGER PRIMARY KEY, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_is_null_rowid_note ON physical_index_is_null_rowid(note)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid VALUES (1, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid VALUES (2, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid VALUES (3, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid VALUES (4, NULL)");

        var rows = DbHelper.Column(_conn, "SELECT id FROM physical_index_is_null_rowid WHERE note IS NULL ORDER BY id");

        Assert.Equal(new[] { "2", "4" }, rows);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id FROM physical_index_is_null_rowid WHERE note IS NULL ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IndexCoveredResult");
        Assert.DoesNotContain(explain, r => r[1] == "OpenRead");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "ResultRow");
    }

    [Fact]
    public void IndexIsNullRowidProjection_WithLimitUsesFusedIndexResult()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_is_null_rowid_limit (id INTEGER PRIMARY KEY, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_is_null_rowid_limit_note ON physical_index_is_null_rowid_limit(note)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid_limit VALUES (1, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid_limit VALUES (2, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid_limit VALUES (3, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_is_null_rowid_limit VALUES (4, NULL)");

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM physical_index_is_null_rowid_limit WHERE note IS NULL ORDER BY id LIMIT 2");

        Assert.Equal(new[] { "2", "3" }, rows);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id FROM physical_index_is_null_rowid_limit WHERE note IS NULL ORDER BY id LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IndexCoveredResult");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");
        Assert.DoesNotContain(explain, r => r[1] == "OpenRead");
        Assert.DoesNotContain(explain, r => r[1] == "ResultRow");
    }

    [Fact]
    public void CoveredIndexEqualityProjection_UsesGenericCoveredResult()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_covered_eq_result (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_covered_eq_result_category_amount ON physical_covered_eq_result(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_covered_eq_result VALUES (1, 7, 100, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_covered_eq_result VALUES (2, 3, 200, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_covered_eq_result VALUES (3, 7, 150, 'c')");

        var rows = DbHelper.Query(_conn, "SELECT category, amount FROM physical_covered_eq_result WHERE category = 7");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "7", "100" }, rows[0]);
        Assert.Equal(new[] { "7", "150" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT category, amount FROM physical_covered_eq_result WHERE category = 7");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IndexCoveredResult");
        Assert.DoesNotContain(explain, r => r[1] == "OpenRead");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "ResultRow");
    }

    [Fact]
    public void IndexMultiPointProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_in (id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_in_category ON physical_index_in(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in VALUES (1, 3, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in VALUES (2, 7, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in VALUES (3, 9, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in VALUES (4, 11, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_in WHERE category IN (3, 9)");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r[0] == "1" && r[1] == "Alice");
        Assert.Contains(rows, r => r[0] == "3" && r[1] == "Cara");

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_in WHERE category IN (3, 9)");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
    }

    [Fact]
    public void IndexMultiPointWithSorter_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_in_sort (id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_in_sort_category ON physical_index_in_sort(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_sort VALUES (1, 3, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_sort VALUES (2, 7, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_sort VALUES (3, 9, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_sort VALUES (4, 11, 'Drew')");

        var rows = DbHelper.Query(_conn,
            "SELECT id, name FROM physical_index_in_sort WHERE category IN (3, 9) ORDER BY name");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "3", "Alice" }, rows[0]);
        Assert.Equal(new[] { "1", "Cara" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, name FROM physical_index_in_sort WHERE category IN (3, 9) ORDER BY name");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void IndexedOrRowidProjection_UsesBothIndexesAndDeduplicates()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_or (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_or_category ON physical_index_or(category)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_or_amount ON physical_index_or(amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or VALUES (1, 3, 100)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or VALUES (2, 7, 777)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or VALUES (3, 3, 777)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or VALUES (4, 9, 900)");

        var rows = DbHelper.Column(_conn, "SELECT id FROM physical_index_or WHERE category = 3 OR amount = 777");

        Assert.Equal(3, rows.Count);
        Assert.Contains("1", rows);
        Assert.Contains("2", rows);
        Assert.Contains("3", rows);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id FROM physical_index_or WHERE category = 3 OR amount = 777");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Equal(2, explain.Count(r => r[1] == "OpenIndex"));
        Assert.Contains(explain, r => r[1] == "IntSetTest");
        Assert.DoesNotContain(explain, r => r[1] == "Rewind");
    }

    [Fact]
    public void IndexedOrRowidProjection_DeduplicatesBitmapAndPooledSetRowids()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_or_large (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_or_large_category ON physical_index_or_large(category)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_or_large_amount ON physical_index_or_large(amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or_large VALUES (1, 3, 777)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or_large VALUES (65, 3, 777)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_or_large VALUES (130, 3, 777)");

        const string sql =
            "SELECT id FROM physical_index_or_large WHERE category = 3 OR amount = 777";
        var first = DbHelper.Column(_conn, sql);
        var second = DbHelper.Column(_conn, sql);

        Assert.Equal(3, first.Count);
        Assert.Equal(new[] { "1", "65", "130" }, first.OrderBy(long.Parse).ToArray());
        Assert.Equal(3, second.Count);
        Assert.Equal(new[] { "1", "65", "130" }, second.OrderBy(long.Parse).ToArray());
    }

    [Fact]
    public void IsNullRowidProjection_UsesFusedScan()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_is_null_scan (id INTEGER PRIMARY KEY, note TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_is_null_scan VALUES (1, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_is_null_scan VALUES (2, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_is_null_scan VALUES (3, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_is_null_scan VALUES (4, NULL)");

        var rows = DbHelper.Column(_conn, "SELECT id FROM physical_is_null_scan WHERE note IS NULL ORDER BY id");

        Assert.Equal(new[] { "2", "4" }, rows);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id FROM physical_is_null_scan WHERE note IS NULL ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IsNullRowidResult");
        Assert.DoesNotContain(explain, r => r[1] == "Column");
        Assert.DoesNotContain(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void CoveringIndexRangeRowidKeyProjection_UsesFusedResult()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_between_fast (id INTEGER PRIMARY KEY, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_between_fast_amount ON physical_between_fast(amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast VALUES (1, 50, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast VALUES (2, 100, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast VALUES (3, 150, 'c')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast VALUES (4, 250, 'd')");

        var rows = DbHelper.Query(_conn, "SELECT id, amount FROM physical_between_fast WHERE amount BETWEEN 100 AND 199");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "100" }, rows[0]);
        Assert.Equal(new[] { "3", "150" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, amount FROM physical_between_fast WHERE amount BETWEEN 100 AND 199");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IndexCoveredResult");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "ResultRow");
    }

    [Fact]
    public void CoveringIndexRangeRowidKeyProjection_WithLimitUsesFusedResult()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_between_fast_limit (id INTEGER PRIMARY KEY, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_between_fast_limit_amount ON physical_between_fast_limit(amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast_limit VALUES (1, 50, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast_limit VALUES (2, 100, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast_limit VALUES (3, 150, 'c')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast_limit VALUES (4, 175, 'd')");
        DbHelper.Exec(_conn, "INSERT INTO physical_between_fast_limit VALUES (5, 250, 'e')");

        var rows = DbHelper.Query(_conn,
            "SELECT id, amount FROM physical_between_fast_limit WHERE amount BETWEEN 100 AND 199 LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "100" }, rows[0]);
        Assert.Equal(new[] { "3", "150" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, amount FROM physical_between_fast_limit WHERE amount BETWEEN 100 AND 199 LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IndexCoveredResult");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "ResultRow");
    }

    [Fact]
    public void CoveredIndexMultiPointResidual_AvoidsTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_in_cover_residual (id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_in_cover_residual_category ON physical_index_in_cover_residual(category)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_in_cover_residual_category_name ON physical_index_in_cover_residual(category, name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_cover_residual VALUES (1, 3, 'keep')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_cover_residual VALUES (2, 3, 'drop')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_cover_residual VALUES (3, 9, 'keep')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_in_cover_residual VALUES (4, 11, 'keep')");

        var rows = DbHelper.Query(_conn,
            "SELECT category, name FROM physical_index_in_cover_residual WHERE category IN (3, 9) AND name = 'keep' ORDER BY category");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "3", "keep" }, rows[0]);
        Assert.Equal(new[] { "9", "keep" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT category, name FROM physical_index_in_cover_residual WHERE category IN (3, 9) AND name = 'keep' ORDER BY category");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "IndexColumnStringNe");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void IndexLikePrefixProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_like_prefix (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_like_prefix_name ON physical_index_like_prefix(name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix VALUES (1, 'Prod00100')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix VALUES (2, 'prod00101')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix VALUES (3, 'Other')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_like_prefix WHERE name LIKE 'prod001%'");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r[0] == "1" && r[1] == "Prod00100");
        Assert.Contains(rows, r => r[0] == "2" && r[1] == "prod00101");

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_like_prefix WHERE name LIKE 'prod001%'");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.DoesNotContain(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void IndexLikePrefixWithSorter_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_like_prefix_sort (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_like_prefix_sort_name ON physical_index_like_prefix_sort(name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix_sort VALUES (3, 'prod00102')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix_sort VALUES (1, 'Prod00100')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix_sort VALUES (2, 'prod00101')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_prefix_sort VALUES (4, 'Other')");

        var rows = DbHelper.Query(_conn,
            "SELECT id, name FROM physical_index_like_prefix_sort WHERE name LIKE 'prod001%' ORDER BY id");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "1", "Prod00100" }, rows[0]);
        Assert.Equal(new[] { "2", "prod00101" }, rows[1]);
        Assert.Equal(new[] { "3", "prod00102" }, rows[2]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, name FROM physical_index_like_prefix_sort WHERE name LIKE 'prod001%' ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void CoveredIndexLikePrefixResidual_AvoidsTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_like_cover_residual (id INTEGER PRIMARY KEY, name TEXT, tag TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_like_cover_residual_name ON physical_index_like_cover_residual(name)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_like_cover_residual_name_tag ON physical_index_like_cover_residual(name, tag)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_cover_residual VALUES (1, 'Prod00100', 'keep')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_cover_residual VALUES (2, 'prod00101', 'drop')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_cover_residual VALUES (3, 'prod00102', 'keep')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_like_cover_residual VALUES (4, 'Other', 'keep')");

        var rows = DbHelper.Query(_conn,
            "SELECT name, tag FROM physical_index_like_cover_residual WHERE name LIKE 'prod001%' AND tag = 'keep' ORDER BY name");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r[0] == "Prod00100" && r[1] == "keep");
        Assert.Contains(rows, r => r[0] == "prod00102" && r[1] == "keep");

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT name, tag FROM physical_index_like_cover_residual WHERE name LIKE 'prod001%' AND tag = 'keep' ORDER BY name");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "IndexColumnStringNe");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void CaseSensitiveLikeBackedIndexRange_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 1");
        DbHelper.Exec(_conn, "CREATE TABLE physical_case_like_range (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_case_like_range_name ON physical_case_like_range(name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range VALUES (1, 'Prod00100')");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range VALUES (2, 'Prod00101')");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range VALUES (3, 'prod00102')");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range VALUES (4, 'Prod00200')");

        var rows = DbHelper.Query(_conn,
            "SELECT id, name FROM physical_case_like_range WHERE name LIKE 'Prod001%' ORDER BY id");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "Prod00100" }, rows[0]);
        Assert.Equal(new[] { "2", "Prod00101" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, name FROM physical_case_like_range WHERE name LIKE 'Prod001%' ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.DoesNotContain(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void CaseSensitiveLikeBackedIndexRange_WithTableResidualStaysPhysical()
    {
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 1");
        DbHelper.Exec(_conn, "CREATE TABLE physical_case_like_range_residual (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_case_like_range_residual_name ON physical_case_like_range_residual(name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range_residual VALUES (1, 'Prod00100', 30)");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range_residual VALUES (2, 'Prod00101', 18)");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range_residual VALUES (3, 'prod00102', 40)");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_range_residual VALUES (4, 'Prod00200', 50)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, age FROM physical_case_like_range_residual WHERE name LIKE 'Prod001%' AND age > 20 ORDER BY id");

        Assert.Single(rows);
        Assert.Equal(new[] { "1", "30" }, rows[0]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, age FROM physical_case_like_range_residual WHERE name LIKE 'Prod001%' AND age > 20 ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "NotExists");
        Assert.Contains(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void CaseSensitiveLikeBackedCoveringIndexRange_WithResidualAvoidsTableLookup()
    {
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 1");
        DbHelper.Exec(_conn, "CREATE TABLE physical_case_like_cover_residual (id INTEGER PRIMARY KEY, name TEXT, tag TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_case_like_cover_residual_name_tag ON physical_case_like_cover_residual(name, tag)");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_cover_residual VALUES (1, 'Prod00100', 'keep')");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_cover_residual VALUES (2, 'Prod00101', 'drop')");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_cover_residual VALUES (3, 'prod00102', 'keep')");
        DbHelper.Exec(_conn, "INSERT INTO physical_case_like_cover_residual VALUES (4, 'Prod00200', 'keep')");

        var rows = DbHelper.Query(_conn,
            "SELECT name, tag FROM physical_case_like_cover_residual WHERE name LIKE 'Prod001%' AND tag = 'keep' ORDER BY name");

        Assert.Single(rows);
        Assert.Equal(new[] { "Prod00100", "keep" }, rows[0]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT name, tag FROM physical_case_like_cover_residual WHERE name LIKE 'Prod001%' AND tag = 'keep' ORDER BY name");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "IndexColumnStringNe");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "IfNot");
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
    public void CoveredIndexRangeProjection_AvoidsTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_range_cover (id INTEGER PRIMARY KEY, price INTEGER, category TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_range_cover_price_category ON physical_index_range_cover(price, category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_cover VALUES (1, 10, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_cover VALUES (2, 20, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_cover VALUES (3, 30, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_cover VALUES (4, 40, 'c')");

        var rows = DbHelper.Query(_conn,
            "SELECT price, category FROM physical_index_range_cover WHERE price >= 20 AND price <= 40 AND category = 'b' ORDER BY price");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "20", "b" }, rows[0]);
        Assert.Equal(new[] { "30", "b" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT price, category FROM physical_index_range_cover WHERE price >= 20 AND price <= 40 AND category = 'b' ORDER BY price");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "IndexColumnStringNe");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
    }

    [Fact]
    public void CoveredIndexRangeDescendingOrder_StreamsReverseWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_range_desc (id INTEGER PRIMARY KEY, price INTEGER, category TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_range_desc_price_category ON physical_index_range_desc(price, category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_desc VALUES (1, 10, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_desc VALUES (2, 20, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_desc VALUES (3, 30, 'c')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_desc VALUES (4, 40, 'd')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_range_desc VALUES (5, 50, 'e')");

        var rows = DbHelper.Query(_conn,
            "SELECT price, category FROM physical_index_range_desc WHERE price >= 20 AND price <= 50 ORDER BY price DESC LIMIT 3");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "50", "e" }, rows[0]);
        Assert.Equal(new[] { "40", "d" }, rows[1]);
        Assert.Equal(new[] { "30", "c" }, rows[2]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT price, category FROM physical_index_range_desc WHERE price >= 20 AND price <= 50 ORDER BY price DESC LIMIT 3");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekLE");
        Assert.Contains(explain, r => r[1] == "IdxLT");
        Assert.Contains(explain, r => r[1] == "Prev");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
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
    public void CoveredIndexScanProjection_AvoidsTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_scan_cover (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_scan_cover_age_name ON physical_index_scan_cover(age, name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan_cover VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan_cover VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan_cover VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT id, age, name FROM physical_index_scan_cover ORDER BY age");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "2", "20", "Alice" }, rows[0]);
        Assert.Equal(new[] { "3", "30", "Bob" }, rows[1]);
        Assert.Equal(new[] { "1", "40", "Cara" }, rows[2]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, age, name FROM physical_index_scan_cover ORDER BY age");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "Rewind");
        Assert.Contains(explain, r => r[1] == "IdxRowid");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
    }

    [Fact]
    public void LimitProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_limit (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit VALUES (3, 'Cara')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_limit LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "Alice" }, rows[0]);
        Assert.Equal(new[] { "2", "Bob" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_limit LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");
    }

    [Fact]
    public void LimitZeroProjection_StopsBeforeScan()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_limit_zero (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit_zero VALUES (1, 'Alice')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_limit_zero LIMIT 0");

        Assert.Empty(rows);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_limit_zero LIMIT 0");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IfNot");
    }

    [Fact]
    public void LimitOffsetProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_limit_offset (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit_offset VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit_offset VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit_offset VALUES (3, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_limit_offset VALUES (4, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_limit_offset LIMIT 2 OFFSET 1");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);
        Assert.Equal(new[] { "3", "Cara" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_limit_offset LIMIT 2 OFFSET 1");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "IfPos");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");
    }

    [Fact]
    public void OrderedIndexScanLimit_StopsThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_index_scan_limit (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_index_scan_limit_age ON physical_index_scan_limit(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan_limit VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan_limit VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_index_scan_limit VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_index_scan_limit ORDER BY age LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "Alice" }, rows[0]);
        Assert.Equal(new[] { "3", "Bob" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_index_scan_limit ORDER BY age LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
    }

    [Fact]
    public void SortProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_sort (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_sort ORDER BY age");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "2", "Alice" }, rows[0]);
        Assert.Equal(new[] { "3", "Bob" }, rows[1]);
        Assert.Equal(new[] { "1", "Cara" }, rows[2]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_sort ORDER BY age");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
        Assert.Contains(explain, r => r[1] == "SorterSort");
        Assert.Contains(explain, r => r[1] == "SorterData");
        Assert.Contains(explain, r => r[1] == "SorterNext");
    }

    [Fact]
    public void SortProjection_HandlesDescendingOrder()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_sort_desc (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_desc VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_desc VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_desc VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_sort_desc ORDER BY age DESC");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "1", "Cara" }, rows[0]);
        Assert.Equal(new[] { "3", "Bob" }, rows[1]);
        Assert.Equal(new[] { "2", "Alice" }, rows[2]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_sort_desc ORDER BY age DESC");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
    }

    [Fact]
    public void SortProjection_AllowsProjectedSortColumn()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_sort_projected (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_projected VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_projected VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_projected VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT age, name FROM physical_sort_projected ORDER BY age");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "20", "Alice" }, rows[0]);
        Assert.Equal(new[] { "30", "Bob" }, rows[1]);
        Assert.Equal(new[] { "40", "Cara" }, rows[2]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT age, name FROM physical_sort_projected ORDER BY age");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "SorterData");
    }

    [Fact]
    public void SortLimitProjection_AppliesLimitAfterSorting()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_sort_limit (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit VALUES (3, 30, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit VALUES (4, 10, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_sort_limit ORDER BY age LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "4", "Drew" }, rows[0]);
        Assert.Equal(new[] { "2", "Alice" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_sort_limit ORDER BY age LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "SorterData");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");

        var opcodes = DbHelper.Column(_conn, "EXPLAIN SELECT id, name FROM physical_sort_limit ORDER BY age LIMIT 2", col: 1);
        int sorterCheck = opcodes.IndexOf("SorterCheck");
        int rowid = opcodes.IndexOf("Rowid");
        int sorterInsert = opcodes.IndexOf("SorterInsert");
        Assert.True(sorterCheck >= 0);
        Assert.True(rowid > sorterCheck);
        Assert.True(sorterInsert > rowid);
    }

    [Fact]
    public void SortLimitProjection_AllowsProjectedSortColumn()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_sort_limit_projected (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_projected VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_projected VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_projected VALUES (3, 30, 'Bob')");

        var rows = DbHelper.Query(_conn, "SELECT age FROM physical_sort_limit_projected ORDER BY age LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "20" }, rows[0]);
        Assert.Equal(new[] { "30" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT age FROM physical_sort_limit_projected ORDER BY age LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");
    }

    [Fact]
    public void SortLimitProjection_MarksPhysicalSorterForTopK()
    {
        var parser = new Parser("SELECT id, name FROM physical_topk ORDER BY age DESC LIMIT 2");
        var select = Assert.IsType<Select>(Assert.Single(parser.ParseAll()));
        var schema = new DatabaseSchema();
        schema.AddTable(new TableInfo
        {
            Name = "physical_topk",
            RootPage = 2,
            Columns = new List<ColumnInfo>
            {
                new() { Name = "id", TypeName = "INTEGER", Index = 0 },
                new() { Name = "age", TypeName = "INTEGER", Index = 1 },
                new() { Name = "name", TypeName = "TEXT", Index = 2 },
            }
        });

        var compiled = SelectCompiler.Compile(select, schema);

        Assert.NotNull(compiled.Vdbe.SortMetadata);
        var sortMeta = Assert.Single(compiled.Vdbe.SortMetadata.Values);
        Assert.True(sortMeta.UseExternalSort);
        Assert.Equal(2, sortMeta.Limit);
        Assert.Equal(1, sortMeta.SortColumnCount);
        Assert.True(sortMeta.SortDescending);
        Assert.Contains(compiled.Vdbe.AOp, op => op.Opcode == Opcode.Noop && op.P4.Z == "physical-plan compiler");
    }

    [Fact]
    public void WhereSortProjection_UsesPhysicalCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_where_sort (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort VALUES (3, 30, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort VALUES (4, 10, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_where_sort WHERE age > 20 ORDER BY name");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "3", "Bob" }, rows[0]);
        Assert.Equal(new[] { "1", "Cara" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id, name FROM physical_where_sort WHERE age > 20 ORDER BY name");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] is "IfNot" or "LeInt");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void WhereSortLimitProjection_UsesPhysicalTopKPruning()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_where_sort_limit (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort_limit VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort_limit VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort_limit VALUES (3, 30, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_where_sort_limit VALUES (4, 10, 'Drew')");

        var rows = DbHelper.Query(_conn, "SELECT id, name FROM physical_where_sort_limit WHERE age > 10 ORDER BY age DESC LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "Cara" }, rows[0]);
        Assert.Equal(new[] { "3", "Bob" }, rows[1]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id, name FROM physical_where_sort_limit WHERE age > 10 ORDER BY age DESC LIMIT 2",
            col: 1);

        Assert.Contains("SorterOpen", opcodes);
        int ifNot = opcodes.IndexOf("IfNot");
        int sorterCheck = opcodes.IndexOf("SorterCheck");
        int sorterInsert = opcodes.IndexOf("SorterInsert");
        Assert.True(ifNot >= 0);
        Assert.True(sorterCheck > ifNot);
        Assert.True(sorterInsert > sorterCheck);
    }

    [Fact]
    public void WhereOrderByCompositeIndex_StreamsWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_idx_order (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_idx_order_category_amount ON physical_idx_order(category, amount)");
        DbHelper.Exec(_conn, """
            INSERT INTO physical_idx_order VALUES
                (1, 7, 30, 'c'),
                (2, 7, 10, 'a'),
                (3, 8, 5, 'x'),
                (4, 7, 20, 'b')
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT category, amount FROM physical_idx_order WHERE category = 7 ORDER BY amount LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "7", "10" }, rows[0]);
        Assert.Equal(new[] { "7", "20" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT category, amount FROM physical_idx_order WHERE category = 7 ORDER BY amount LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
        Assert.DoesNotContain(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void CoveredIndexResidualPredicate_UsesPhysicalCompilerWithoutTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_cover_residual (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_cover_residual_category_amount_note ON physical_cover_residual(category, amount, note)");
        DbHelper.Exec(_conn, """
            INSERT INTO physical_cover_residual VALUES
                (1, 7, 30, 'c'),
                (2, 7, 10, 'a'),
                (3, 8, 5, 'x'),
                (4, 7, 20, 'b')
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT category, note FROM physical_cover_residual WHERE category = 7 AND note = 'b' ORDER BY amount");

        Assert.Single(rows);
        Assert.Equal(new[] { "7", "b" }, rows[0]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT category, note FROM physical_cover_residual WHERE category = 7 AND note = 'b' ORDER BY amount");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
        Assert.DoesNotContain(explain, r => r[1] == "SorterOpen");
    }

    [Fact]
    public void NonCoveringIndexResidualPredicateWithSorter_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_noncover_residual_sort (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_noncover_residual_sort_category ON physical_noncover_residual_sort(category)");
        DbHelper.Exec(_conn, """
            INSERT INTO physical_noncover_residual_sort VALUES
                (1, 7, 30, 'drop'),
                (2, 7, 10, 'keep'),
                (3, 8, 5, 'keep'),
                (4, 7, 20, 'keep')
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT id, note FROM physical_noncover_residual_sort WHERE category = 7 AND note = 'keep' ORDER BY amount");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "keep" }, rows[0]);
        Assert.Equal(new[] { "4", "keep" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, note FROM physical_noncover_residual_sort WHERE category = 7 AND note = 'keep' ORDER BY amount");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "NotExists");
        Assert.Contains(explain, r => r[1] == "IfNot");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void SortLimitOffsetProjection_AppliesOffsetAfterSorting()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_sort_limit_offset (id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_offset VALUES (1, 40, 'Cara')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_offset VALUES (2, 20, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_offset VALUES (3, 30, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_sort_limit_offset VALUES (4, 10, 'Drew')");

        const string sql =
            "SELECT id, name FROM physical_sort_limit_offset ORDER BY age LIMIT 2 OFFSET 1";
        var rows = DbHelper.Query(_conn, sql);

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "Alice" }, rows[0]);
        Assert.Equal(new[] { "3", "Bob" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN " + sql);

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "SorterOpen");
        Assert.Contains(explain, r => r[1] == "IfPos");
        Assert.Contains(explain, r => r[1] == "DecrJumpZero");

        var select = Assert.IsType<Select>(new Parser(sql).ParseAll()[0]);
        var compiled = SelectCompiler.Compile(select, _conn.Schema);
        var metadata = Assert.Single(compiled.Vdbe.SortMetadata!);
        Assert.True(metadata.Value.UseExternalSort);
        Assert.Equal(3, metadata.Value.Limit);
    }

    [Theory]
    [InlineData("SELECT id FROM physical_sort_topk_fallback ORDER BY age LIMIT 2 OFFSET ?1")]
    [InlineData("SELECT id FROM physical_sort_topk_fallback ORDER BY age LIMIT 2147483647 OFFSET 1")]
    [InlineData("SELECT id FROM physical_sort_topk_fallback ORDER BY age LIMIT 2 WITH TIES")]
    public void SortTopK_UnsafeBoundsFallBackToFullSorter(string sql)
    {
        var parser = new Parser(sql);
        var select = Assert.IsType<Select>(Assert.Single(parser.ParseAll()));
        var schema = new DatabaseSchema();
        schema.AddTable(new TableInfo
        {
            Name = "physical_sort_topk_fallback",
            RootPage = 2,
            Columns = new List<ColumnInfo>
            {
                new() { Name = "id", TypeName = "INTEGER", Index = 0 },
                new() { Name = "age", TypeName = "INTEGER", Index = 1 },
            }
        });

        var compiled = SelectCompiler.Compile(select, schema);

        Assert.Null(compiled.Vdbe.SortMetadata);
        Assert.DoesNotContain(compiled.Vdbe.AOp, op => op.Opcode == Opcode.SorterCheck);
    }

    [Fact]
    public void CountStarAggregate_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_count_star (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star VALUES (2, 'Bob')");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star VALUES (3, 'Cara')");

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM physical_count_star");

        Assert.Equal("3", count);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*) FROM physical_count_star");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Count");
        Assert.DoesNotContain(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void CountStarAggregate_WithWhereExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_count_star_filtered (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_count_star_filtered_amount ON physical_count_star_filtered(amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star_filtered VALUES (1, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star_filtered VALUES (2, 50)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star_filtered VALUES (3, 500)");

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM physical_count_star_filtered WHERE amount >= 50");

        Assert.Equal("2", count);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*) FROM physical_count_star_filtered WHERE amount >= 50");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IndexCountRange");
        Assert.DoesNotContain(explain, r => r[1] == "AggStep");
        Assert.DoesNotContain(explain, r => r[1] == "AggFinal");
    }

    [Fact]
    public void CountStarAggregate_WithIsNullWhereUsesPhysicalIndexOnlyCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_count_star_null_filtered (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_count_star_null_filtered_amount ON physical_count_star_null_filtered(amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star_null_filtered VALUES (1, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star_null_filtered VALUES (2, 50)");
        DbHelper.Exec(_conn, "INSERT INTO physical_count_star_null_filtered VALUES (3, NULL)");

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM physical_count_star_null_filtered WHERE amount IS NULL");

        Assert.Equal("2", count);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*) FROM physical_count_star_null_filtered WHERE amount IS NULL");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "Rewind");
        Assert.Contains(explain, r => r[1] == "IndexCountRange");
        Assert.DoesNotContain(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void TableAggregate_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_table_agg (id INTEGER PRIMARY KEY, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_agg VALUES (1, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_agg VALUES (2, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_agg VALUES (3, NULL)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(age), SUM(age) FROM physical_table_agg");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "30" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(age), SUM(age) FROM physical_table_agg");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "TableAgg");
        Assert.DoesNotContain(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void TableAggregate_MixesCountStarWithColumnAggregate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_table_agg_mixed (id INTEGER PRIMARY KEY, score INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_agg_mixed VALUES (1, 7)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_agg_mixed VALUES (2, 11)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_agg_mixed VALUES (3, NULL)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(*), COUNT(score), SUM(score) FROM physical_table_agg_mixed");

        Assert.Single(rows);
        Assert.Equal(new[] { "3", "2", "18" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*), COUNT(score), SUM(score) FROM physical_table_agg_mixed");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "TableAgg");
        Assert.DoesNotContain(explain, r => r[1] == "Count");
    }

    [Fact]
    public void FilteredAggregate_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg (id INTEGER PRIMARY KEY, age INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg VALUES (1, 20, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg VALUES (2, 30, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg VALUES (3, 40, 15)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(age), SUM(amount) FROM physical_filtered_agg WHERE age >= 30");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "25" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(age), SUM(amount) FROM physical_filtered_agg WHERE age >= 30");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "AggStep");
        Assert.Contains(explain, r => r[1] == "AggFinal");
        Assert.DoesNotContain(explain, r => r[1] == "TableAgg");
    }

    [Fact]
    public void FilteredAggregate_UsesIndexedRangeThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_indexed (id INTEGER PRIMARY KEY, age INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_indexed_age ON physical_filtered_agg_indexed(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_indexed VALUES (1, 20, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_indexed VALUES (2, 30, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_indexed VALUES (3, 40, 15)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_indexed VALUES (4, 50, 20)");

        var rows = DbHelper.Query(_conn, "SELECT SUM(amount), MAX(age) FROM physical_filtered_agg_indexed WHERE age >= 30 AND age < 50");

        Assert.Single(rows);
        Assert.Equal(new[] { "25", "40" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT SUM(amount), MAX(age) FROM physical_filtered_agg_indexed WHERE age >= 30 AND age < 50");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void FilteredAggregate_MixesCountStarWithColumnAggregateThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_mixed (id INTEGER PRIMARY KEY, age INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_mixed_age ON physical_filtered_agg_mixed(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_mixed VALUES (1, 20, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_mixed VALUES (2, 30, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_mixed VALUES (3, 40, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_mixed VALUES (4, 50, 20)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(*), COUNT(amount), SUM(amount) FROM physical_filtered_agg_mixed WHERE age >= 30");

        Assert.Single(rows);
        Assert.Equal(new[] { "3", "2", "30" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*), COUNT(amount), SUM(amount) FROM physical_filtered_agg_mixed WHERE age >= 30");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "AggStep");
        Assert.Contains(explain, r => r[1] == "AggFinal");
    }

    [Fact]
    public void FilteredAggregate_WithIsNullWhereUsesPhysicalIndexSeek()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_null (id INTEGER PRIMARY KEY, age INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_null_age ON physical_filtered_agg_null(age)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_null VALUES (1, NULL, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_null VALUES (2, 30, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_null VALUES (3, NULL, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_null VALUES (4, NULL, 20)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(*), COUNT(amount), SUM(amount) FROM physical_filtered_agg_null WHERE age IS NULL");

        Assert.Single(rows);
        Assert.Equal(new[] { "3", "2", "25" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*), COUNT(amount), SUM(amount) FROM physical_filtered_agg_null WHERE age IS NULL");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "Rewind");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void FilteredAggregate_WithInWhereUsesPhysicalIndexMultiPoint()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_in (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_in_category ON physical_filtered_agg_in(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in VALUES (1, 3, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in VALUES (2, 7, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in VALUES (3, 9, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in VALUES (4, 11, 40)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_in WHERE category IN (3, 9)");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "25" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_in WHERE category IN (3, 9)");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void FilteredAggregate_WithInWhereUsesCoveringIndexWithoutTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_in_cover (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_in_cover_category ON physical_filtered_agg_in_cover(category)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_in_cover_category_amount ON physical_filtered_agg_in_cover(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in_cover VALUES (1, 3, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in_cover VALUES (2, 7, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in_cover VALUES (3, 9, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_in_cover VALUES (4, 11, 40)");

        var rows = DbHelper.Query(_conn,
            "SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_in_cover WHERE category IN (3, 9)");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "25" }, rows[0]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_in_cover WHERE category IN (3, 9)");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGT");
        Assert.Contains(explain, r => r[1] == "AggStep");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
    }

    [Fact]
    public void FilteredAggregate_WithLikePrefixUsesPhysicalIndexRange()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_like (id INTEGER PRIMARY KEY, name TEXT, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_like_name ON physical_filtered_agg_like(name)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_like VALUES (1, 'Prod00100', 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_like VALUES (2, 'prod00101', 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_like VALUES (3, 'Other', 20)");

        var rows = DbHelper.Query(_conn, "SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_like WHERE name LIKE 'prod001%'");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "15" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_like WHERE name LIKE 'prod001%'");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "AggStep");
    }

    [Fact]
    public void FilteredAggregate_WithLikePrefixUsesCoveringIndexWithoutTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_filtered_agg_like_cover (id INTEGER PRIMARY KEY, name TEXT, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_like_cover_name ON physical_filtered_agg_like_cover(name)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_filtered_agg_like_cover_name_amount ON physical_filtered_agg_like_cover(name, amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_like_cover VALUES (1, 'Prod00100', 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_like_cover VALUES (2, 'prod00101', 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_filtered_agg_like_cover VALUES (3, 'Other', 20)");

        var rows = DbHelper.Query(_conn,
            "SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_like_cover WHERE name LIKE 'prod001%'");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "15" }, rows[0]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT COUNT(*), SUM(amount) FROM physical_filtered_agg_like_cover WHERE name LIKE 'prod001%'");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SeekGE");
        Assert.Contains(explain, r => r[1] == "IdxGE");
        Assert.Contains(explain, r => r[1] == "AggStep");
        Assert.DoesNotContain(explain, r => r[1] == "NotExists");
    }

    [Fact]
    public void DuplicateProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_duplicate (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_duplicate VALUES (1, 'Alice')");

        var rows = DbHelper.Query(_conn, "SELECT name, name FROM physical_duplicate");

        Assert.Single(rows);
        Assert.Equal(new[] { "Alice", "Alice" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name, name FROM physical_duplicate");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Column" && r[2] == "0" && r[3] == "1");
    }

    [Fact]
    public void DefaultExpressionProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_default_projection (id INTEGER PRIMARY KEY, score INTEGER DEFAULT 7)");
        DbHelper.Exec(_conn, "INSERT INTO physical_default_projection(id, score) VALUES (1, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_default_projection(id) VALUES (2)");

        var rows = DbHelper.Query(_conn, "SELECT score, score FROM physical_default_projection ORDER BY id");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "null", "null" }, rows[0]);
        Assert.Equal(new[] { "7", "7" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT score, score FROM physical_default_projection");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Column");
        Assert.DoesNotContain(explain, r => r[1] == "NotNull");
    }

    [Fact]
    public void VirtualGeneratedColumnProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_generated_projection (id INTEGER PRIMARY KEY, value INTEGER, doubled INTEGER GENERATED ALWAYS AS (value * 2) VIRTUAL)");
        DbHelper.Exec(_conn, "INSERT INTO physical_generated_projection(id, value) VALUES (1, 6)");

        var rows = DbHelper.Query(_conn, "SELECT doubled FROM physical_generated_projection");

        Assert.Single(rows);
        Assert.Equal(new[] { "12" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT doubled FROM physical_generated_projection");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Multiply");
    }

    [Fact]
    public void StarProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_star_projection (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_star_projection VALUES (1, 'Alice', 30)");

        var rows = DbHelper.Query(_conn, "SELECT * FROM physical_star_projection");

        Assert.Single(rows);
        Assert.Equal(new[] { "1", "Alice", "30" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT * FROM physical_star_projection");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "ResultRow" && r[3] == "3");
    }

    [Fact]
    public void TableStarProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_table_star_projection (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_table_star_projection VALUES (1, 'Alice')");

        var rows = DbHelper.Query(_conn, "SELECT p.* FROM physical_table_star_projection p");

        Assert.Single(rows);
        Assert.Equal(new[] { "1", "Alice" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT p.* FROM physical_table_star_projection p");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "ResultRow" && r[3] == "2");
    }

    [Fact]
    public void MixedStarProjection_PreservesProjectionOrder()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_mixed_star_projection (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO physical_mixed_star_projection VALUES (1, 'Alice')");

        var rows = DbHelper.Query(_conn, "SELECT name, * FROM physical_mixed_star_projection");

        Assert.Single(rows);
        Assert.Equal(new[] { "Alice", "1", "Alice" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name, * FROM physical_mixed_star_projection");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "ResultRow" && r[3] == "3");
    }

    [Fact]
    public void OrderByExpression_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_order_expr (id INTEGER PRIMARY KEY, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_expr VALUES (1, 10.0, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_expr VALUES (2, 4.0, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_expr VALUES (3, 7.5, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_expr VALUES (4, 2.0, 100)");

        var rows = DbHelper.Query(_conn, "SELECT id FROM physical_order_expr ORDER BY price * stock DESC LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "4" }, rows[0]);
        Assert.Equal(new[] { "2" }, rows[1]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT id FROM physical_order_expr ORDER BY price * stock DESC LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Multiply");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void ScalarExpressionProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_expr_projection (id INTEGER PRIMARY KEY, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection VALUES (1, 10.0, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection VALUES (2, 4.0, 20)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, price * stock AS inventory_value FROM physical_expr_projection ORDER BY id");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "50.0" }, rows[0]);
        Assert.Equal(new[] { "2", "80.0" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, price * stock AS inventory_value FROM physical_expr_projection ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Multiply");
        Assert.Contains(explain, r => r[1] == "ResultRow" && r[3] == "2");
    }

    [Fact]
    public void IndexedScalarExpressionProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_expr_projection_indexed (id INTEGER PRIMARY KEY, category INTEGER, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_expr_projection_indexed_category ON physical_expr_projection_indexed(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection_indexed VALUES (1, 7, 10.0, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection_indexed VALUES (2, 9, 4.0, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection_indexed VALUES (3, 7, 2.0, 100)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, price * stock AS inventory_value FROM physical_expr_projection_indexed WHERE category = 7");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "50.0" }, rows[0]);
        Assert.Equal(new[] { "3", "200.0" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, price * stock AS inventory_value FROM physical_expr_projection_indexed WHERE category = 7");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "Multiply");
    }

    [Fact]
    public void IndexedWhereWithSorterExpressionProjection_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_expr_projection_indexed_sort (id INTEGER PRIMARY KEY, category INTEGER, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_expr_projection_indexed_sort_category ON physical_expr_projection_indexed_sort(category)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection_indexed_sort VALUES (3, 7, 2.0, 100)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection_indexed_sort VALUES (1, 7, 10.0, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_expr_projection_indexed_sort VALUES (2, 9, 4.0, 20)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, price * stock AS inventory_value FROM physical_expr_projection_indexed_sort WHERE category = 7 ORDER BY id");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "50.0" }, rows[0]);
        Assert.Equal(new[] { "3", "200.0" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, price * stock AS inventory_value FROM physical_expr_projection_indexed_sort WHERE category = 7 ORDER BY id");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "OpenIndex");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
        Assert.Contains(explain, r => r[1] == "Multiply");
    }

    [Fact]
    public void EqualityPrefixCompositeIndexReverseOrder_StreamsThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_eq_prefix_reverse (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_eq_prefix_reverse_category_amount ON physical_eq_prefix_reverse(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO physical_eq_prefix_reverse VALUES (1, 7, 30)");
        DbHelper.Exec(_conn, "INSERT INTO physical_eq_prefix_reverse VALUES (2, 7, 10)");
        DbHelper.Exec(_conn, "INSERT INTO physical_eq_prefix_reverse VALUES (3, 8, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_eq_prefix_reverse VALUES (4, 7, 20)");

        var rows = DbHelper.Query(_conn,
            "SELECT category, amount FROM physical_eq_prefix_reverse WHERE category = 7 ORDER BY amount DESC LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "7", "30" }, rows[0]);
        Assert.Equal(new[] { "7", "20" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT category, amount FROM physical_eq_prefix_reverse WHERE category = 7 ORDER BY amount DESC LIMIT 2");
        var opcodes = explain.Select(r => r[1]).ToList();

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekLE", opcodes);
        Assert.Contains("IdxLT", opcodes);
        Assert.Contains("IndexCoveredResult", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
    }

    [Fact]
    public void OrderByProjectionAlias_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_order_alias (id INTEGER PRIMARY KEY, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_alias VALUES (1, 10.0, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_alias VALUES (2, 4.0, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_alias VALUES (3, 2.0, 100)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, price * stock AS inventory_value FROM physical_order_alias ORDER BY inventory_value DESC LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "3", "200.0" }, rows[0]);
        Assert.Equal(new[] { "2", "80.0" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, price * stock AS inventory_value FROM physical_order_alias ORDER BY inventory_value DESC LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Multiply");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }

    [Fact]
    public void OrderByProjectionOrdinal_ExecutesThroughPhysicalPlanCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_order_ordinal (id INTEGER PRIMARY KEY, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_ordinal VALUES (1, 10.0, 5)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_ordinal VALUES (2, 4.0, 20)");
        DbHelper.Exec(_conn, "INSERT INTO physical_order_ordinal VALUES (3, 2.0, 100)");

        var rows = DbHelper.Query(_conn,
            "SELECT price * stock AS inventory_value, id FROM physical_order_ordinal ORDER BY 1 DESC LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "200.0", "3" }, rows[0]);
        Assert.Equal(new[] { "80.0", "2" }, rows[1]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT price * stock AS inventory_value, id FROM physical_order_ordinal ORDER BY 1 DESC LIMIT 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.Contains(explain, r => r[1] == "Multiply");
        Assert.Contains(explain, r => r[1] == "SorterInsert");
    }
}
