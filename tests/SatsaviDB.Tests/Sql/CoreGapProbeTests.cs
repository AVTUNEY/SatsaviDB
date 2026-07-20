using System;
using System.Collections.Generic;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class CoreGapProbeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public CoreGapProbeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void StrictTable_RejectsWrongType()
    {
        DbHelper.Exec(_conn, "CREATE TABLE s(id INTEGER, name TEXT) STRICT");
        DbHelper.Exec(_conn, "INSERT INTO s VALUES(1,'hello')");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO s VALUES('bad', 1)"));
    }

    [Fact]
    public void WithoutRowId_BasicQuery()
    {
        DbHelper.Exec(_conn, "CREATE TABLE wr(k TEXT PRIMARY KEY, v INT) WITHOUT ROWID");
        DbHelper.Exec(_conn, "INSERT INTO wr VALUES('a',1),('b',2)");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT v FROM wr WHERE k='b'"));
    }

    [Fact]
    public void Lag_WithOffset()
    {
        DbHelper.Exec(_conn, "CREATE TABLE n(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO n VALUES(1,10),(2,20),(3,30)");
        var r = DbHelper.Column(_conn, "SELECT LAG(v,1) OVER (ORDER BY id) FROM n");
        Assert.Equal(new[] { "null", "10", "20" }, r);
    }

    [Fact]
    public void WindowRowsBetween_SumPreceding()
    {
        DbHelper.Exec(_conn, "CREATE TABLE wt(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO wt VALUES(1,1),(2,2),(3,3),(4,4)");
        var r = DbHelper.Column(_conn, "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM wt");
        Assert.Equal(new[] { "1", "3", "5", "7" }, r);
    }

    [Fact]
    public void FullOuterJoin_AllRows_WithNulls()
    {
        DbHelper.Exec(_conn, "CREATE TABLE fa(id INT, v TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE fb(id INT, w TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO fa VALUES(1,'a'),(2,'b')");
        DbHelper.Exec(_conn, "INSERT INTO fb VALUES(2,'x'),(3,'y')");
        var r = DbHelper.Column(_conn,
            "SELECT COALESCE(fa.id, fb.id) FROM fa FULL OUTER JOIN fb ON fa.id=fb.id ORDER BY 1");
        Assert.Equal(new[] { "1", "2", "3" }, r);
    }

    [Fact]
    public void ExplainQueryPlan_Runs()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ep(id INT, v INT)");
        var r = DbHelper.Column(_conn, "EXPLAIN QUERY PLAN SELECT * FROM ep WHERE id=1");
        Assert.NotEmpty(r);
    }

    [Fact]
    public void ExplainQueryPlan_UsesRelationalPlanTree_ForSimpleSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE plan_users(id INT PRIMARY KEY, name TEXT, age INT)");

        var rows = DbHelper.Query(_conn, "EXPLAIN QUERY PLAN SELECT name FROM plan_users WHERE age > 20 ORDER BY name LIMIT 5");
        var details = rows.Select(r => r[3]).ToArray();

        Assert.Contains("LOGICAL OPTIMIZATION", details);
        Assert.Contains("LOGICAL PLAN", details);
        Assert.Contains(details, d => d.StartsWith("LOGICAL PROJECT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("LOGICAL FILTER", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("PROJECT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("SORT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("LIMIT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.Contains("SCAN plan_users", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainQueryPlan_ShowsIndexAccessPath()
    {
        DbHelper.Exec(_conn, "CREATE TABLE plan_idx(id INT PRIMARY KEY, age INT, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_plan_idx_age ON plan_idx(age)");

        var rows = DbHelper.Query(_conn, "EXPLAIN QUERY PLAN SELECT name FROM plan_idx WHERE age = 30");
        var details = rows.Select(r => r[3]).ToArray();

        Assert.Contains(details, d => d.Contains("USING INDEX idx_plan_idx_age", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainQueryPlan_UsesLogicalPlannerTrace_ForSimpleBoundSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_explain_users(id INT PRIMARY KEY, age INT, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_logical_explain_age ON logical_explain_users(age)");

        var rows = DbHelper.Query(_conn, "EXPLAIN QUERY PLAN SELECT name FROM logical_explain_users WHERE age = 30");
        var details = rows.Select(r => r[3]).ToArray();

        Assert.Contains("LOGICAL OPTIMIZATION", details);
        Assert.Contains("LOGICAL PLAN", details);
        Assert.Contains(details, d => d.Contains("RULE predicate pushdown", StringComparison.Ordinal));
        Assert.Contains(details, d => d.Contains("RULE projection pruning", StringComparison.Ordinal));
        Assert.Contains("PHYSICAL PLAN", details);
        Assert.Contains(details, d => d.Contains("SEARCH logical_explain_users USING INDEX idx_logical_explain_age", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainQueryPlan_FallsBackToRelationalPlanner_ForUnsupportedLogicalShape()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_explain_ordered(id INT PRIMARY KEY, age INT, name TEXT)");

        var rows = DbHelper.Query(_conn,
            "EXPLAIN QUERY PLAN SELECT age FROM (SELECT age FROM logical_explain_ordered) s");
        var details = rows.Select(r => r[3]).ToArray();

        Assert.DoesNotContain("LOGICAL OPTIMIZATION", details);
        Assert.Contains(details, d => d.Contains("SUBQUERY", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainQueryPlan_UsesLogicalPlanner_ForDistinct()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_explain_distinct(id INT PRIMARY KEY, age INT, name TEXT)");

        var rows = DbHelper.Query(_conn,
            "EXPLAIN QUERY PLAN SELECT DISTINCT age FROM logical_explain_distinct WHERE age > 20 ORDER BY age LIMIT 2");
        var details = rows.Select(r => r[3]).ToArray();

        Assert.Contains("LOGICAL OPTIMIZATION", details);
        Assert.Contains(details, d => d.StartsWith("DISTINCT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("SORT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("LIMIT/OFFSET", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplainQueryPlan_UsesLogicalPlanner_ForGroupedAggregate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_explain_grouped(id INT PRIMARY KEY, age INT, amount INT)");

        var rows = DbHelper.Query(_conn,
            "EXPLAIN QUERY PLAN SELECT age, COUNT(*), SUM(amount) FROM logical_explain_grouped GROUP BY age HAVING SUM(amount) > 10 ORDER BY age LIMIT 3");
        var details = rows.Select(r => r[3]).ToArray();

        Assert.Contains("LOGICAL OPTIMIZATION", details);
        Assert.Contains(details, d => d.Contains("AGGREGATE", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("SORT", StringComparison.Ordinal));
        Assert.Contains(details, d => d.StartsWith("LIMIT/OFFSET", StringComparison.Ordinal));
    }

    [Fact]
    public void PhysicalPlanBuilder_ProducesSingleTableIndexAccessPath()
    {
        DbHelper.Exec(_conn, "CREATE TABLE physical_plan_idx(id INT PRIMARY KEY, age INT, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_physical_plan_age ON physical_plan_idx(age)");

        var select = (Select)new Parser("SELECT name FROM physical_plan_idx WHERE age = 30").ParseOne();

        Assert.True(SelectPlanBuilder.TryGetSingleTableAccessPath(select, _conn.Schema, caseSensitiveLike: false, out var accessPath));
        Assert.Equal(QueryPlan.PlanType.IndexEquality, accessPath.Type);
        Assert.Equal("idx_physical_plan_age", accessPath.IndexName);

        var plan = SelectPlanBuilder.Build(select, _conn.Schema);
        Assert.NotNull(plan.SingleTableAccessPath);
        Assert.Equal(QueryPlan.PlanType.IndexEquality, plan.SingleTableAccessPath.Type);
        Assert.Equal("idx_physical_plan_age", plan.SingleTableAccessPath.IndexName);
    }

    [Fact]
    public void ExplainQueryPlan_IncludesEstimatedRowsAndCost()
    {
        DbHelper.Exec(_conn, "CREATE TABLE plan_cost(id INT PRIMARY KEY, age INT, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_plan_cost_age ON plan_cost(age)");
        DbHelper.Exec(_conn, "INSERT INTO plan_cost VALUES (1, 10, 'a'), (2, 20, 'b'), (3, 20, 'c'), (4, 30, 'd')");
        DbHelper.Exec(_conn, "ANALYZE");

        var select = (Select)new Parser("SELECT name FROM plan_cost WHERE age = 20").ParseOne();
        var plan = SelectPlanBuilder.Build(select, _conn.Schema);

        Assert.NotNull(plan.SingleTableAccessPath);
        Assert.True(plan.Physical.EstimatedRows > 0);
        Assert.True(plan.Physical.EstimatedCost > 0);

        var details = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT name FROM plan_cost WHERE age = 20",
            col: 3);

        Assert.Contains(details, d => d.Contains("rows=", StringComparison.Ordinal));
        Assert.Contains(details, d => d.Contains("cost=", StringComparison.Ordinal));
    }

    [Fact]
    public void PhysicalPlanBuilder_PrefersIndexedJoin_WhenInnerJoinKeyHasIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE jp_users(id INT PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE jp_orders(id INT PRIMARY KEY, user_id INT, total INT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_jp_orders_user_id ON jp_orders(user_id)");

        var select = (Select)new Parser("""
            SELECT u.name, o.total
            FROM jp_users u
            JOIN jp_orders o ON o.user_id = u.id
            """).ParseOne();

        var strategies = SelectPlanBuilder.GetJoinStrategies(select, _conn.Schema);

        Assert.True(strategies.Length > 1);
        Assert.Equal(PhysicalPlanKind.IndexedJoin, strategies[1]);

        var plan = SelectPlanBuilder.Build(select, _conn.Schema);
        Assert.NotNull(plan.JoinOrder);
        Assert.False(plan.JoinOrder.Reordered);
        Assert.Equal(PhysicalPlanKind.IndexedJoin, plan.JoinStrategies[1]);
    }

    [Fact]
    public void PhysicalPlanBuilder_UsesHashJoin_ForEqualityJoinWithoutInnerIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE hj_users(id INT PRIMARY KEY, external_id INT, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE hj_orders(id INT PRIMARY KEY, user_id INT, total INT)");

        var select = (Select)new Parser("""
            SELECT u.name, o.total
            FROM hj_users u
            JOIN hj_orders o ON o.user_id = u.external_id
            """).ParseOne();

        var strategies = SelectPlanBuilder.GetJoinStrategies(select, _conn.Schema);

        Assert.True(strategies.Length > 1);
        Assert.Equal(PhysicalPlanKind.HashJoin, strategies[1]);

        var plan = SelectPlanBuilder.Build(select, _conn.Schema);
        Assert.Equal(PhysicalPlanKind.HashJoin, plan.JoinStrategies[1]);
    }

    [Fact]
    public void JoinOrderPlanner_ChoosesFilteredConnectedTableAsDriver()
    {
        DbHelper.Exec(_conn, "CREATE TABLE jo_a(id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE jo_b(id INTEGER PRIMARY KEY, a_id INT, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE jo_c(id INTEGER PRIMARY KEY, b_id INT, name TEXT)");

        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 1000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO jo_a VALUES ({i}, 'a{i}')");
        for (int i = 1; i <= 100; i++)
            DbHelper.Exec(_conn, $"INSERT INTO jo_b VALUES ({i}, {i}, 'b{i}')");
        for (int i = 1; i <= 10000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO jo_c VALUES ({i}, {(i % 100) + 1}, 'c{i}')");
        DbHelper.Exec(_conn, "COMMIT");
        DbHelper.Exec(_conn, "ANALYZE");

        var select = (Select)new Parser("""
            SELECT a.name, b.name, c.name
            FROM jo_a a
            JOIN jo_b b ON b.a_id = a.id
            JOIN jo_c c ON c.b_id = b.id
            WHERE c.id = 1234
            """).ParseOne();

        var order = JoinOrderPlanner.Plan(select, _conn.Schema);

        Assert.True(order.Reordered);
        Assert.Equal(new[] { 2, 1, 0 }, order.OriginalIndexes.ToArray());

        var plan = SelectPlanBuilder.Build(select, _conn.Schema);
        Assert.NotNull(plan.JoinOrder);
        Assert.True(plan.JoinOrder.Reordered);
        Assert.Equal(new[] { 2, 1, 0 }, plan.JoinOrder.OriginalIndexes.ToArray());

        var details = SelectPlanBuilder.Explain(select, _conn.Schema).Select(r => r.Detail).ToArray();
        int cScan = Array.FindIndex(details, d => d.Contains("SCAN jo_c AS c", StringComparison.Ordinal));
        int bScan = Array.FindIndex(details, d => d.Contains("SCAN jo_b AS b", StringComparison.Ordinal));
        int aScan = Array.FindIndex(details, d => d.Contains("SCAN jo_a AS a", StringComparison.Ordinal));
        Assert.True(cScan >= 0);
        Assert.True(bScan > cScan);
        Assert.True(aScan > bScan);

        Assert.True(JoinOrderPlanner.ApplyBestOrder(select, _conn.Schema));
        Assert.Equal("c", select.From[0].Alias);
        Assert.Equal("b", select.From[1].Alias);
        Assert.Equal("a", select.From[2].Alias);

        var rows = DbHelper.Query(_conn, """
            SELECT a.name, b.name, c.name
            FROM jo_a a
            JOIN jo_b b ON b.a_id = a.id
            JOIN jo_c c ON c.b_id = b.id
            WHERE c.id = 1234
            """);

        Assert.Single(rows);
        Assert.Equal("a35", rows[0][0]);
        Assert.Equal("b35", rows[0][1]);
        Assert.Equal("c1234", rows[0][2]);
    }

    [Fact]
    public void JoinOrderPlanner_ReordersNonUniqueIndexedFanout()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench_like(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup_like(category INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup_pair_like(category INTEGER, bucket INTEGER, label TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_like_category_amount ON bench_like(category, amount)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_lookup_pair_like_category_bucket_label ON lookup_pair_like(category, bucket, label)");

        DbHelper.Exec(_conn, "BEGIN");
        for (int category = 0; category < 32; category++)
        {
            DbHelper.Exec(_conn, $"INSERT INTO lookup_like VALUES ({category}, 'label-{category}')");
            for (int bucket = 0; bucket < 10; bucket++)
                DbHelper.Exec(_conn, $"INSERT INTO lookup_pair_like VALUES ({category}, {bucket}, 'pair-{category}-{bucket}')");
        }

        // Keep this above 3,200 rows: a generic 1% equality estimate would make
        // the 32-row lookup table appear cheaper than the primary-key filter.
        for (int i = 1; i <= 10000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO bench_like VALUES ({i}, {i & 31}, {(i * 37) % 1000})");
        DbHelper.Exec(_conn, "COMMIT");
        DbHelper.Exec(_conn, "ANALYZE");

        var select = (Select)new Parser("""
            SELECT b.id, p.label, l.label
            FROM lookup_like l
            JOIN lookup_pair_like p ON p.category = l.category
            JOIN bench_like b ON b.category = p.category
            WHERE b.id = 777
            """).ParseOne();

        var order = JoinOrderPlanner.Plan(select, _conn.Schema);
        Assert.True(order.Reordered);
        Assert.Equal(new[] { 2, 1, 0 }, order.OriginalIndexes);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN SELECT b.id, p.label, l.label
            FROM lookup_like l
            JOIN lookup_pair_like p ON p.category = l.category
            JOIN bench_like b ON b.category = p.category
            WHERE b.id = 777
            """, col: 1);
        Assert.Contains("SeekGE", opcodes);
        Assert.Contains("IdxGT", opcodes);
        Assert.Contains("NotExists", opcodes);
        Assert.DoesNotContain("Rewind", opcodes);

        var rows = DbHelper.Query(_conn, """
            SELECT b.id, p.label, l.label
            FROM lookup_like l
            JOIN lookup_pair_like p ON p.category = l.category
            JOIN bench_like b ON b.category = p.category
            WHERE b.id = 777
            """);

        Assert.Equal(10, rows.Count);

        var compositeSelect = (Select)new Parser("""
            SELECT b.id, p.label
            FROM bench_like b
            JOIN lookup_pair_like p
              ON p.category = b.category AND p.bucket = (b.amount / 100)
            WHERE b.id < 2000
            """).ParseOne();

        var compositeOrder = JoinOrderPlanner.Plan(compositeSelect, _conn.Schema);
        Assert.False(compositeOrder.Reordered);
        Assert.Equal(new[] { 0, 1 }, compositeOrder.OriginalIndexes);

        var compositeOpcodes = DbHelper.Column(_conn, """
            EXPLAIN SELECT b.id, p.label
            FROM bench_like b
            JOIN lookup_pair_like p
              ON p.category = b.category AND p.bucket = (b.amount / 100)
            WHERE b.id < 2000
            """, col: 1);
        Assert.Contains("SeekGE", compositeOpcodes);
        Assert.DoesNotContain("IdxRowid", compositeOpcodes);
    }

    [Fact]
    public void DateFunc_BasicDate()
    {
        var r = DbHelper.Scalar(_conn, "SELECT date('2024-01-15')");
        Assert.Equal("2024-01-15", r);
    }

    [Fact]
    public void DateFunc_AddDays()
    {
        var r = DbHelper.Scalar(_conn, "SELECT date('2024-01-15', '+1 day')");
        Assert.Equal("2024-01-16", r);
    }

    [Fact]
    public void Strftime_YearMonth()
    {
        var r = DbHelper.Scalar(_conn, "SELECT strftime('%Y-%m', '2024-03-15')");
        Assert.Equal("2024-03", r);
    }

    [Fact]
    public void AlterTable_DropColumn()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INT, b TEXT, c REAL)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'x',1.5)");
        DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN b");
        var cols = DbHelper.Column(_conn, "PRAGMA table_info(t)");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM pragma_table_info('t')"));
    }

    [Fact]
    public void AlterTable_RenameColumn()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t2(a INT, b TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t2 VALUES(1,'hello')");
        DbHelper.Exec(_conn, "ALTER TABLE t2 RENAME COLUMN b TO name");
        Assert.Equal("hello", DbHelper.Scalar(_conn, "SELECT name FROM t2 WHERE a=1"));
    }

    [Fact]
    public void GenerateSeries_Basic()
    {
        var r = DbHelper.Column(_conn, "SELECT value FROM generate_series(1,5)");
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, r);
    }

    [Fact]
    public void MultipleUpdateColumns()
    {
        DbHelper.Exec(_conn, "CREATE TABLE u(a INT, b INT, c INT)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES(1,2,3)");
        DbHelper.Exec(_conn, "UPDATE u SET b=20, c=30 WHERE a=1");
        Assert.Equal("20", DbHelper.Scalar(_conn, "SELECT b FROM u"));
        Assert.Equal("30", DbHelper.Scalar(_conn, "SELECT c FROM u"));
    }

    [Fact]
    public void InsertOrReplace_OnPkConflict()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ir(id INT PRIMARY KEY, v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO ir VALUES(1,'old')");
        DbHelper.Exec(_conn, "INSERT OR REPLACE INTO ir VALUES(1,'new')");
        Assert.Equal("new", DbHelper.Scalar(_conn, "SELECT v FROM ir WHERE id=1"));
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM ir"));
    }

    [Fact]
    public void SubselectInUpdate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE base(id INT, v INT)");
        DbHelper.Exec(_conn, "CREATE TABLE ref(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO base VALUES(1,0)");
        DbHelper.Exec(_conn, "INSERT INTO ref VALUES(1,99)");
        DbHelper.Exec(_conn, "UPDATE base SET v = (SELECT v FROM ref WHERE ref.id=base.id)");
        Assert.Equal("99", DbHelper.Scalar(_conn, "SELECT v FROM base WHERE id=1"));
    }
}
