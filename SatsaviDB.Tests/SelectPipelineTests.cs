using System;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SelectPipelineTests : IDisposable
{
    private readonly SatsaviConnection _conn = DbHelper.OpenMemory();

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SupportedSingleTableSelect_UsesPhysicalCompilerMarkerOnly()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_users VALUES (1, 'Alice')");

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name FROM pipeline_users WHERE id = 1");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void ConstantRowSelect_UsesPhysicalCompilerMarkerOnly()
    {
        var rows = DbHelper.Query(_conn, "SELECT 1 + 2");

        Assert.Single(rows);
        Assert.Equal(new[] { "3" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT 1 + 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void ConstantRowSelect_AppliesWhereAndLimitThroughPhysicalCompiler()
    {
        Assert.Empty(DbHelper.Query(_conn, "SELECT 1 WHERE 0"));
        Assert.Empty(DbHelper.Query(_conn, "SELECT 1 LIMIT 0"));
        Assert.Empty(DbHelper.Query(_conn, "SELECT 1 LIMIT 1 OFFSET 1"));

        var rows = DbHelper.Query(_conn, "SELECT 7 WHERE 1 LIMIT 1 OFFSET 0");

        Assert.Single(rows);
        Assert.Equal(new[] { "7" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT 7 WHERE 1 LIMIT 1 OFFSET 0");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void ConstantDerivedTableSelect_UsesPhysicalCompilerMarkerOnly()
    {
        var rows = DbHelper.Query(_conn, "SELECT value FROM (SELECT 42 AS value) AS s");

        Assert.Single(rows);
        Assert.Equal(new[] { "42" }, rows[0]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT value FROM (SELECT 42 AS value) AS s");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void ConstantDerivedTableStarSelect_UsesPhysicalCompilerWithLegacyDisabled()
    {
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT s.* FROM (SELECT 42 AS value, 'ok' AS label) AS s");

        Assert.Single(rows);
        Assert.Equal(new[] { "42", "ok" }, rows[0]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void UnsupportedPhysicalSelect_UsesLegacyCompilerMarker()
    {
        var rows = DbHelper.Query(_conn, "SELECT value FROM (SELECT 42 AS value LIMIT 1) AS s");

        Assert.Single(rows);
        Assert.Equal(new[] { "42" }, rows[0]);
        Assert.Equal("constant SELECT shape was not accepted by physical-plan codegen", _conn.LastLegacySelectFallbackReason);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT value FROM (SELECT 42 AS value LIMIT 1) AS s");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsPhysicalSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_no_legacy (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_no_legacy VALUES (1, 'Alice')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT name FROM pipeline_no_legacy WHERE id = 1");

        Assert.Single(rows);
        Assert.Equal(new[] { "Alice" }, rows[0]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsParameterizedRowidSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_parameterized (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_parameterized VALUES (1, 'Alice'), (2, 'Bob')");
        _conn.DisableLegacySelectFallback = true;

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM pipeline_parameterized WHERE id = ?1";
        cmd.Parameters.AddWithValue("?1", 2);

        var result = cmd.ExecuteScalar();

        Assert.Equal("Bob", result);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsRowidAliasSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_rowid_alias (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_rowid_alias VALUES (1, 'Alice'), (2, 'Bob')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT rowid, name FROM pipeline_rowid_alias WHERE rowid = 2");

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "Bob" }, rows[0]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsHiddenRowidSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_hidden_rowid (name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_hidden_rowid VALUES ('Alice'), ('Bob')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT rowid, name FROM pipeline_hidden_rowid ORDER BY rowid");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "Alice" }, rows[0]);
        Assert.Equal(new[] { "2", "Bob" }, rows[1]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsTriggerPseudoColumnSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_trigger_row (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER pipeline_trigger_row_ai AFTER INSERT ON pipeline_trigger_row
            BEGIN SELECT NEW.id, NEW.name; END");
        _conn.DisableLegacySelectFallback = true;

        DbHelper.Exec(_conn, "INSERT INTO pipeline_trigger_row VALUES (1, 'Alice')");

        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsTriggerPseudoColumnWhereRaise()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_trigger_guard (id INTEGER, val INTEGER)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER pipeline_trigger_guard_bi BEFORE INSERT ON pipeline_trigger_guard
            BEGIN SELECT RAISE(ABORT, 'negative') WHERE NEW.val < 0; END");
        _conn.DisableLegacySelectFallback = true;

        DbHelper.Exec(_conn, "INSERT INTO pipeline_trigger_guard VALUES (1, 10)");
        var ex = Assert.Throws<SatsaviException>(() =>
            DbHelper.Exec(_conn, "INSERT INTO pipeline_trigger_guard VALUES (2, -1)"));

        Assert.Contains("negative", ex.Message);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsSimpleViewProjection()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_view_users (id INTEGER, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_view_users VALUES (1, 'Alice', 30), (2, 'Bob', 15), (3, 'Carol', 40)");
        DbHelper.Exec(_conn, "CREATE VIEW pipeline_adults AS SELECT name, age FROM pipeline_view_users WHERE age >= 18");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT name FROM pipeline_adults ORDER BY name");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "Alice" }, rows[0]);
        Assert.Equal(new[] { "Carol" }, rows[1]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsSimpleViewCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_view_count_users (id INTEGER, dept INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_view_count_users VALUES (1, 1), (2, 1), (3, 2)");
        DbHelper.Exec(_conn, "CREATE VIEW pipeline_dept_one AS SELECT * FROM pipeline_view_count_users WHERE dept = 1");
        _conn.DisableLegacySelectFallback = true;

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM pipeline_dept_one");

        Assert.Equal("2", count);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsSimpleDistinctProjection()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_distinct_users (name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_distinct_users VALUES ('Alice'), ('Bob'), ('Alice')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT DISTINCT name FROM pipeline_distinct_users");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r[0] == "Alice");
        Assert.Contains(rows, r => r[0] == "Bob");
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsSimpleDistinctProjectionWithFilter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_distinct_filtered (dept INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_distinct_filtered VALUES (1, 'Alice'), (1, 'Alice'), (2, 'Alice'), (1, 'Bob')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT DISTINCT name FROM pipeline_distinct_filtered WHERE dept = 1");

        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r[0] == "Alice");
        Assert.Contains(rows, r => r[0] == "Bob");
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsOrderedDistinctProjection()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_distinct_ordered (name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_distinct_ordered VALUES ('Bob'), ('Alice'), ('Bob'), ('Carol')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT DISTINCT name FROM pipeline_distinct_ordered ORDER BY name");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "Alice" }, rows[0]);
        Assert.Equal(new[] { "Bob" }, rows[1]);
        Assert.Equal(new[] { "Carol" }, rows[2]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsOrderedDistinctProjectionWithLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_distinct_ordered_limit (name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_distinct_ordered_limit VALUES ('Bob'), ('Alice'), ('Bob'), ('Carol')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT DISTINCT name FROM pipeline_distinct_ordered_limit ORDER BY name LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "Alice" }, rows[0]);
        Assert.Equal(new[] { "Bob" }, rows[1]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsGroupByWithoutAggregatesAsDistinct()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_group_distinct (dept TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_group_distinct VALUES ('HR'), ('Eng'), ('HR'), ('Mkt')");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn, "SELECT dept FROM pipeline_group_distinct GROUP BY dept ORDER BY dept");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "Eng" }, rows[0]);
        Assert.Equal(new[] { "HR" }, rows[1]);
        Assert.Equal(new[] { "Mkt" }, rows[2]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_AllowsGroupedAggregateWithOrderBy()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_group_agg (dept TEXT, salary INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_group_agg VALUES ('HR', 100), ('Eng', 200), ('HR', 50), ('Eng', 25), ('Mkt', 90)");
        _conn.DisableLegacySelectFallback = true;

        var rows = DbHelper.Query(_conn,
            "SELECT dept, COUNT(*), SUM(salary) FROM pipeline_group_agg GROUP BY dept ORDER BY dept");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "Eng", "2", "225" }, rows[0]);
        Assert.Equal(new[] { "HR", "2", "150" }, rows[1]);
        Assert.Equal(new[] { "Mkt", "1", "90" }, rows[2]);
        Assert.Null(_conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_ThrowsOnLegacyOnlySelect()
    {
        _conn.DisableLegacySelectFallback = true;

        var ex = Assert.Throws<SatsaviException>(() =>
            DbHelper.Query(_conn, "SELECT 1 UNION ALL SELECT 2"));

        Assert.Contains("Legacy SELECT fallback disabled", ex.Message);
        Assert.Equal("compound SELECT requires CompoundSelectCompiler", _conn.LastLegacySelectFallbackReason);
    }

    [Fact]
    public void DisableLegacySelectFallback_ThrowsOnCompoundSelect()
    {
        _conn.DisableLegacySelectFallback = true;

        var ex = Assert.Throws<SatsaviException>(() =>
            DbHelper.Query(_conn, "SELECT 1 UNION ALL SELECT 2"));

        Assert.Contains("compound SELECT requires CompoundSelectCompiler", ex.Message);
        Assert.Equal("compound SELECT requires CompoundSelectCompiler", _conn.LastLegacySelectFallbackReason);
    }
}
