using System;
using System.Diagnostics;
using System.Globalization;
using Xunit;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

public class QueryOptimizationTests : IDisposable
{
    private readonly ITestOutputHelper _testOutputHelper;
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public QueryOptimizationTests(ITestOutputHelper testOutputHelper)
    {
        _testOutputHelper = testOutputHelper;
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try
        {
            _conn?.Dispose();
        }
        catch
        {
        }

        try
        {
            DbHelper.DeleteDirectoryRecursive(_tempDir);
        }
        catch
        {
        }
    }

    [Fact]
    public void IndexedOrPredicateOnDifferentColumnsDeduplicatesRowids()
    {
        DbHelper.Exec(_conn, "CREATE TABLE or_t(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_or_t_category ON or_t(category)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_or_t_amount ON or_t(amount)");
        DbHelper.Exec(_conn, "INSERT INTO or_t VALUES (1, 3, 10), (2, 4, 777), (3, 3, 777), (4, 5, 20)");

        var rows = DbHelper.Column(_conn, "SELECT id FROM or_t WHERE category = 3 OR amount = 777");
        rows.Sort(StringComparer.Ordinal);

        Assert.Equal(new List<string> { "1", "2", "3" }, rows);
    }

    [Fact]
    public void QueryOptimizer_BasicJoinQuery()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1 (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE t2 (ref_id INTEGER, score INTEGER)");

        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, "INSERT INTO t2 VALUES (1, 50), (2, 60), (3, 70)");

        var sw = Stopwatch.StartNew();
        var result = DbHelper.Query(_conn, @"
                SELECT t1.id, t1.name, t2.score 
                FROM t1 
                INNER JOIN t2 ON t1.id = t2.ref_id
                WHERE t2.score > 55
                ORDER BY t2.score DESC");
        sw.Stop();

        Assert.Equal(2, result.Count);
        Assert.Equal(["3", "c", "70"], result[0]);
        Assert.Equal(["2", "b", "60"], result[1]);

        _testOutputHelper.WriteLine($"✓ JOIN query returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void BasicQueries_StillWorkAfterOptimization()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1 (id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (1, 10), (2, 20), (3, 30)");

        var countResult = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM t1");
        Assert.Equal("3", countResult);
        _testOutputHelper.WriteLine($"✓ SELECT COUNT(*) returned {countResult}");

        var whereResult = DbHelper.Query(_conn, "SELECT val FROM t1 WHERE val > 15 ORDER BY val");
        Assert.Equal(2, whereResult.Count);
        Assert.Equal(["20"], whereResult[0]);
        Assert.Equal(["30"], whereResult[1]);
        _testOutputHelper.WriteLine($"✓ WHERE clause returned {whereResult.Count} rows");

        var avgResult = DbHelper.Scalar(_conn, "SELECT AVG(val) FROM t1");
        Assert.Equal("20.0", avgResult);
        _testOutputHelper.WriteLine($"✓ AVG function returned {avgResult}");
    }

    [Fact]
    public void IntegerScaledPredicate_PreservesBoundarySemantics()
    {
        DbHelper.Exec(_conn, "CREATE TABLE inventory (id INTEGER PRIMARY KEY, stock INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO inventory VALUES (1, 499), (2, 500), (3, 501), (4, NULL), (5, -1)");

        Assert.Equal(["3"], DbHelper.Column(_conn,
            "SELECT id FROM inventory WHERE stock * 2 > 1000 ORDER BY id"));
        Assert.Equal(["2", "3"], DbHelper.Column(_conn,
            "SELECT id FROM inventory WHERE stock * 2 >= 1000 ORDER BY id"));
        Assert.Equal(["1", "5"], DbHelper.Column(_conn,
            "SELECT id FROM inventory WHERE stock * 2 < 1000 ORDER BY id"));
        Assert.Equal(["1", "2", "5"], DbHelper.Column(_conn,
            "SELECT id FROM inventory WHERE stock * 2 <= 1000 ORDER BY id"));
        Assert.Equal(["3"], DbHelper.Column(_conn,
            "SELECT id FROM inventory WHERE 2 * stock > 1000 ORDER BY id"));
    }

    [Fact]
    public void OrderByExpressionLimit_UsesPhysicalSorterCheckBeforeResultMaterialization()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, price REAL, stock INTEGER)");
        DbHelper.Exec(_conn, """
            INSERT INTO products VALUES
                (1, 10.0, 5),
                (2, 4.0, 20),
                (3, 7.5, 10),
                (4, 2.0, 100)
        """);

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM products ORDER BY price * stock DESC LIMIT 2");
        Assert.Equal(["4", "2"], rows);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id FROM products ORDER BY price * stock DESC LIMIT 2");
        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");

        var opcodes = explain.Select(r => r[1]).ToList();
        int sorterCheck = opcodes.IndexOf("SorterCheck");
        int sorterInsert = opcodes.IndexOf("SorterInsert");
        int multiply = opcodes.IndexOf("Multiply");
        int rowid = opcodes.IndexOf("Rowid");
        Assert.True(sorterCheck >= 0);
        Assert.True(sorterInsert > sorterCheck);
        Assert.True(multiply >= 0);
        Assert.True(rowid > sorterCheck);

        var offsetExplain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id FROM products ORDER BY price * stock DESC LIMIT 2 OFFSET 1");
        Assert.Contains(offsetExplain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");

        var offsetOpcodes = offsetExplain.Select(r => r[1]).ToList();
        int offsetSorterCheck = offsetOpcodes.IndexOf("SorterCheck");
        int offsetSorterInsert = offsetOpcodes.IndexOf("SorterInsert");
        Assert.True(offsetSorterCheck >= 0);
        Assert.True(offsetSorterInsert > offsetSorterCheck);
    }

    [Fact]
    public void OrderByProjection_ReusesSortKeyColumnRegister()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 'b'), (2, 'a')");

        var rows = DbHelper.Column(_conn, "SELECT name FROM products ORDER BY name");
        Assert.Equal(["a", "b"], rows);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT name FROM products ORDER BY name", col: 1);
        int firstColumn = opcodes.IndexOf("FastColumn");
        if (firstColumn < 0)
            firstColumn = opcodes.IndexOf("Column");
        int copy = opcodes.IndexOf("SCopy");
        int sorterInsert = opcodes.IndexOf("SorterInsert");

        Assert.True(firstColumn >= 0);
        Assert.True(copy > firstColumn);
        Assert.True(sorterInsert > copy);
    }

    [Fact]
    public void EqualityPrefixCompositeIndex_SatisfiesOrderByWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_category_amount ON sales(category, amount)");
        DbHelper.Exec(_conn, """
            INSERT INTO sales VALUES
                (1, 7, 30, 'c'),
                (2, 7, 10, 'a'),
                (3, 8, 5, 'x'),
                (4, 7, 20, 'b')
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT category, amount FROM sales WHERE category = 7 ORDER BY amount LIMIT 2");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["7", "10"], rows[0]);
        Assert.Equal(["7", "20"], rows[1]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category, amount FROM sales WHERE category = 7 ORDER BY amount LIMIT 2", col: 1);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
        Assert.Contains("OpenIndex", opcodes);
    }

    [Fact]
    public void EqualityPrefixCompositeIndex_CanReverseForOrderByWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_category_amount ON sales(category, amount)");
        DbHelper.Exec(_conn, """
            INSERT INTO sales VALUES
                (1, 7, 30, 'c'),
                (2, 7, 10, 'a'),
                (3, 8, 5, 'x'),
                (4, 7, 20, 'b')
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT category, amount FROM sales WHERE category = 7 ORDER BY amount DESC LIMIT 2");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["7", "30"], rows[0]);
        Assert.Equal(["7", "20"], rows[1]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category, amount FROM sales WHERE category = 7 ORDER BY amount DESC LIMIT 2", col: 1);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
        Assert.Contains("OpenIndex", opcodes);
        // The fused covering-result opcode advances the native index cursor in
        // reverse when its P5 direction flag is set, so no standalone Prev is
        // required in this plan.
        Assert.Contains("IndexCoveredResult", opcodes);
    }

    [Fact]
    public void OrderedSingleColumnIndexWithLimit_DoesNotPreScanTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_amount ON bench(amount)");
        DbHelper.Exec(_conn, """
            INSERT INTO bench VALUES
                (1, 30),
                (2, 10),
                (3, 20),
                (4, 40)
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT id, amount FROM bench ORDER BY amount LIMIT 2");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["2", "10"], rows[0]);
        Assert.Equal(["3", "20"], rows[1]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id, amount FROM bench ORDER BY amount LIMIT 2", col: 1);
        int openIndex = opcodes.IndexOf("OpenIndex");
        Assert.True(openIndex >= 0);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
        for (int i = 0; i < openIndex; i++)
        {
            Assert.NotEqual("Rewind", opcodes[i]);
            Assert.NotEqual("Next", opcodes[i]);
        }
    }

    [Fact]
    public void LogicalPlannerExecutionAccessPath_IndexEquality_ReturnsRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_exec_idx(id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_logical_exec_age ON logical_exec_idx(age)");
        DbHelper.Exec(_conn, "INSERT INTO logical_exec_idx VALUES (1, 30, 'alice'), (2, 40, 'bob'), (3, 30, 'carol')");

        var rows = DbHelper.Query(_conn,
            "SELECT id, name FROM logical_exec_idx WHERE age = 30 ORDER BY id");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["1", "alice"], rows[0]);
        Assert.Equal(["3", "carol"], rows[1]);
    }

    [Fact]
    public void LogicalPlannerExecutionAccessPath_ResidualPredicateIsEvaluated()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_exec_residual(id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_logical_exec_residual_age ON logical_exec_residual(age)");
        DbHelper.Exec(_conn, """
            INSERT INTO logical_exec_residual VALUES
                (1, 30, 'keep'),
                (2, 30, 'drop'),
                (3, 40, 'keep')
        """);

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM logical_exec_residual WHERE age = 30 AND name = 'keep'");

        Assert.Equal(["1"], rows);
    }

    [Fact]
    public void LogicalPlannerExecutionAccessPath_UnrecognizedResidualFallsBack()
    {
        DbHelper.Exec(_conn, "CREATE TABLE logical_exec_complex(id INTEGER PRIMARY KEY, age INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_logical_exec_complex_age ON logical_exec_complex(age)");
        DbHelper.Exec(_conn, """
            INSERT INTO logical_exec_complex VALUES
                (1, 30, 'keep'),
                (2, 30, 'drop'),
                (3, 40, 'keep')
        """);

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM logical_exec_complex WHERE age = 30 AND name || '' = 'keep'");

        Assert.Equal(["1"], rows);
    }

    [Fact]
    public void ReverseOrderedIndexEquality_DoesNotReadLowerKeys()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_t_amount ON t(amount)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 4), (2, 5), (3, 5), (4, 6)");

        var rows = DbHelper.Query(_conn,
            "SELECT amount FROM t WHERE amount = 5 ORDER BY amount DESC");
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal("5", row[0]));
    }

    [Fact]
    public void DuplicateProjection_UsesPhysicalCompiler()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 'a')");

        var row = DbHelper.Query(_conn, "SELECT name, name FROM products").Single();
        Assert.Equal("a", row[0]?.ToString());
        Assert.Equal("a", row[1]?.ToString());

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name, name FROM products");
        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.True(explain.Count(r => r[1] == "Column" && r[2] == "0" && r[3] == "1") >= 2);
        Assert.Contains(explain, r => r[1] == "ResultRow");
    }

    [Fact]
    public void ProjectionCache_DoesNotBypassDefaultExpressionFallback()
    {
        DbHelper.Exec(_conn, "CREATE TABLE defaults (id INTEGER PRIMARY KEY, score INTEGER DEFAULT 7)");
        DbHelper.Exec(_conn, "INSERT INTO defaults(id, score) VALUES (1, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO defaults(id) VALUES (2)");

        var rows = DbHelper.Query(_conn, "SELECT score, score FROM defaults ORDER BY id");
        Assert.Equal(new[] { "null", "null" }, rows[0]);
        Assert.Equal(new[] { "7", "7" }, rows[1]);
    }

    [Fact]
    public void LikePrefix_UsesIndexRange()
    {
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 1");
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_name ON products(name)");
        DbHelper.Exec(_conn, """
            INSERT INTO products VALUES
                (1, 'Prod00100'),
                (2, 'Prod00101'),
                (3, 'Prod00200'),
                (4, 'Other')
        """);

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM products WHERE name LIKE 'Prod001%' ORDER BY id");
        Assert.Equal(["1", "2"], rows);

        var plan = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT id FROM products WHERE name LIKE 'Prod001%'", col: 3);
        Assert.Contains(plan, p => p.Contains("idx_products_name", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LikePrefix_DefaultCaseInsensitive_PreservesMixedCaseMatches()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_name ON products(name)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 'Prod00100'), (2, 'prod00101'), (3, 'Other')");

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM products WHERE name LIKE 'prod001%' ORDER BY id");
        Assert.Equal(["1", "2"], rows);

        var plan = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT id FROM products WHERE name LIKE 'prod001%'", col: 3);
        Assert.Contains(plan, p => p.Contains("idx_products_name", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LikePrefix_FullScan_UsesColumnPrefixOpcode()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 'Prod00100'), (2, 'prod00101'), (3, 'Other')");

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM products WHERE name LIKE 'prod001%' ORDER BY id");
        Assert.Equal(["1", "2"], rows);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id FROM products WHERE name LIKE 'prod001%' ORDER BY id", col: 1);
        Assert.Contains("LikePrefixColumn", opcodes);
        Assert.DoesNotContain("LikePrefix", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
    }

    [Fact]
    public void IsNull_UsesIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_category ON products(category)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 'Cat_1'), (2, NULL), (3, 'Cat_2')");

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM products WHERE category IS NULL ORDER BY id");
        Assert.Equal(["2"], rows);

        var plan = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT id FROM products WHERE category IS NULL", col: 3);
        Assert.Contains(plan, p => p.Contains("idx_products_category", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnalyzeStats_PreferMoreSelectiveEqualityIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE stats_choice (id INTEGER PRIMARY KEY, low_card INTEGER, high_card INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_stats_low ON stats_choice(low_card)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_stats_high ON stats_choice(high_card)");

        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 100; i++)
            DbHelper.Exec(_conn, $"INSERT INTO stats_choice VALUES ({i}, {i % 2}, {i})");
        DbHelper.Exec(_conn, "COMMIT");
        DbHelper.Exec(_conn, "ANALYZE");

        var rows = DbHelper.Query(_conn,
            "SELECT id FROM stats_choice WHERE low_card = 1 AND high_card = 77");
        Assert.Single(rows);
        Assert.Equal("77", rows[0][0]);

        var plan = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT id FROM stats_choice WHERE low_card = 1 AND high_card = 77", col: 3);
        Assert.Contains(plan, p => p.Contains("idx_stats_high", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan, p => p.Contains("idx_stats_low", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AnalyzeStats_PreferSelectiveLiteralRangeIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE stats_range_choice (id INTEGER PRIMARY KEY, low_card INTEGER, high_card INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_stats_range_low ON stats_range_choice(low_card)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_stats_range_high ON stats_range_choice(high_card)");

        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 100; i++)
            DbHelper.Exec(_conn, $"INSERT INTO stats_range_choice VALUES ({i}, {i % 2}, {i})");
        DbHelper.Exec(_conn, "COMMIT");
        DbHelper.Exec(_conn, "ANALYZE");

        var rows = DbHelper.Query(_conn,
            "SELECT id FROM stats_range_choice WHERE low_card = 1 AND high_card BETWEEN 77 AND 77");
        Assert.Single(rows);
        Assert.Equal("77", rows[0][0]);

        var plan = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT id FROM stats_range_choice WHERE low_card = 1 AND high_card BETWEEN 77 AND 77", col: 3);
        Assert.Contains(plan, p => p.Contains("idx_stats_range_high", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(plan, p => p.Contains("idx_stats_range_low", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CoveredIndexResidualPredicate_AvoidsTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_cover (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_cover_category_amount ON sales_cover(category, amount)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_cover_category_amount_note ON sales_cover(category, amount, note)");
        DbHelper.Exec(_conn, """
            INSERT INTO sales_cover VALUES
                (1, 7, 30, 'c'),
                (2, 7, 10, 'a'),
                (3, 8, 5, 'x'),
                (4, 7, 20, 'b')
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT category, note FROM sales_cover WHERE category = 7 AND note = 'b' ORDER BY amount");
        Assert.Single(rows);
        Assert.Equal(["7", "b"], rows[0]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category, note FROM sales_cover WHERE category = 7 AND note = 'b' ORDER BY amount", col: 1);
        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("NotExists", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
        int columnReads = 0;
        foreach (var opcode in opcodes)
            if (opcode == "Column")
                columnReads++;
        Assert.True(columnReads <= 2);
        int loopGuard = opcodes.IndexOf("IdxGT");
        int directCompare = opcodes.IndexOf("IndexColumnStringNe");
        int firstColumn = opcodes.IndexOf("Column");
        Assert.DoesNotContain("String8", opcodes);
        Assert.True(loopGuard >= 0);
        Assert.True(directCompare > loopGuard);
        Assert.True(firstColumn > directCompare);
    }

    [Fact]
    public void IntegerPrimaryKeyRange_SeeksRowidInsteadOfFullScan()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, """
            INSERT INTO bench VALUES
                (1, 10),
                (2, 20),
                (3, 30),
                (4, 40)
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT id, amount FROM bench WHERE id >= 2 AND id < 4");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["2", "20"], rows[0]);
        Assert.Equal(["3", "30"], rows[1]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id, amount FROM bench WHERE id >= 2 AND id < 4", col: 1);
        Assert.Contains("SeekGE", opcodes);
        Assert.Contains("Ge", opcodes);
        Assert.DoesNotContain("Rewind", opcodes);
        Assert.DoesNotContain("LtInt", opcodes);
        Assert.DoesNotContain("GeInt", opcodes);
    }

    [Fact]
    public void IntegerPrimaryKeyPoint_UsesSingleColumnResultAfterRowidSeek()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 10), (2, 20)");

        var rows = DbHelper.Column(_conn, "SELECT amount FROM bench WHERE id = 2");
        Assert.Equal(["20"], rows);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT amount FROM bench WHERE id = 2", col: 1);
        int seek = opcodes.IndexOf("NotExists");
        int column = opcodes.IndexOf("Column");
        if (column < 0)
            column = opcodes.IndexOf("FastColumn");
        int result = opcodes.IndexOf("ResultRow");

        Assert.True(seek >= 0);
        Assert.True(column == seek + 1);
        Assert.True(result == column + 1);
    }

    [Fact]
    public void IntegerPrimaryKeyPoint_UsesSimpleProjectionAfterRowidSeek()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 3, 10), (2, 7, 20)");

        var rows = DbHelper.Query(_conn, "SELECT id, category, amount FROM bench WHERE id = 2");
        Assert.Single(rows);
        Assert.Equal(["2", "7", "20"], rows[0]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id, category, amount FROM bench WHERE id = 2", col: 1);
        int seek = opcodes.IndexOf("NotExists");
        int rowid = opcodes.IndexOf("Rowid");
        int firstColumn = opcodes.IndexOf("Column");
        int result = opcodes.IndexOf("ResultRow");

        Assert.True(seek >= 0);
        Assert.True(rowid == seek + 1);
        Assert.True(firstColumn > rowid);
        Assert.True(result > firstColumn);
    }

    [Fact]
    public void IntegerPrimaryKeyPoint_WithParameterKeepsVariableAdjacentToRowidSeek()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 10), (2, 20)");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT amount FROM bench WHERE id = ?1";
        cmd.Prepare();
        var id = cmd.Parameters.AddWithValue("?1", 2);
        id.SetInt64(2);

        using (var reader = cmd.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.Equal(20, reader.GetInt64(0));
            Assert.False(reader.Read());
        }

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT amount FROM bench WHERE id = ?1", col: 1);
        int variable = opcodes.IndexOf("Variable");
        int seek = opcodes.IndexOf("NotExists");
        int column = opcodes.IndexOf("Column");
        if (column < 0)
            column = opcodes.IndexOf("FastColumn");

        Assert.True(variable >= 0);
        Assert.True(seek == variable + 1);
        Assert.True(column == seek + 1);
    }

    [Fact]
    public void BetweenRange_OrderBySameIndexDesc_ReturnsOrderedLimitedRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, price REAL)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_price ON products(price)");
        DbHelper.Exec(_conn, """
            INSERT INTO products VALUES
                (1, 10.0),
                (2, 20.0),
                (3, 30.0),
                (4, 40.0),
                (5, 50.0),
                (6, 60.0),
                (7, 70.0),
                (8, 80.0)
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT id, price FROM products WHERE price BETWEEN 20 AND 70 ORDER BY price DESC LIMIT 3");

        Assert.Equal(3, rows.Count);
        Assert.Equal(["7", "70.0"], rows[0]);
        Assert.Equal(["6", "60.0"], rows[1]);
        Assert.Equal(["5", "50.0"], rows[2]);

        var plan = DbHelper.Column(_conn,
            "EXPLAIN QUERY PLAN SELECT id, price FROM products WHERE price BETWEEN 20 AND 70 ORDER BY price DESC LIMIT 3",
            col: 3);
        Assert.Contains(plan, p => p.Contains("idx_products_price", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DistinctOrderBySameColumn_StreamsFromIndex()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_category ON products(category)");
        DbHelper.Exec(_conn, """
            INSERT INTO products VALUES
                (1, 'Cat_2'),
                (2, 'Cat_1'),
                (3, 'Cat_2'),
                (4, 'Cat_3'),
                (5, 'Cat_1')
        """);

        var rows = DbHelper.Column(_conn,
            "SELECT DISTINCT category FROM products ORDER BY category");
        Assert.Equal(["Cat_1", "Cat_2", "Cat_3"], rows);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT DISTINCT category FROM products ORDER BY category");
        Assert.Contains(explain, r => r.Any(c => c == "OpenIndex") &&
                                      r.Any(c => c.Contains("idx_products_category", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(explain, r => r.Any(c => c == "SorterOpen"));
        Assert.DoesNotContain(explain, r => r.Any(c => c == "OpenEphemeral"));
    }

    [Fact]
    public void IndexedRangeOrderBySorter_AppliesOffsetAfterSort()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, price REAL)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_price ON products(price)");
        DbHelper.Exec(_conn, """
            INSERT INTO products VALUES
                (1, 10.0),
                (2, 20.0),
                (3, 30.0),
                (4, 40.0),
                (5, 50.0)
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT id, price FROM products WHERE price BETWEEN 10 AND 50 ORDER BY price DESC, id ASC LIMIT 2 OFFSET 1");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["4", "40.0"], rows[0]);
        Assert.Equal(["3", "30.0"], rows[1]);
    }

    [Fact]
    public void InListOrderByIndexedColumnAndPk_StreamsInOrder()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT, price REAL)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_products_category ON products(category)");
        DbHelper.Exec(_conn, """
            INSERT INTO products VALUES
                (1, 'Cat_3', 10.0),
                (2, 'Cat_11', 20.0),
                (3, 'Cat_7', 30.0),
                (4, 'Cat_3', 40.0),
                (5, 'Cat_19', 50.0),
                (6, 'Cat_11', 60.0)
        """);

        var rows = DbHelper.Query(_conn,
            "SELECT id, category FROM products WHERE category IN ('Cat_3','Cat_7','Cat_11','Cat_19') ORDER BY category, id");

        Assert.Equal(6, rows.Count);
        Assert.Equal(["2", "Cat_11"], rows[0]);
        Assert.Equal(["6", "Cat_11"], rows[1]);
        Assert.Equal(["5", "Cat_19"], rows[2]);
        Assert.Equal(["1", "Cat_3"], rows[3]);
        Assert.Equal(["4", "Cat_3"], rows[4]);
        Assert.Equal(["3", "Cat_7"], rows[5]);

        var explain = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, category FROM products WHERE category IN ('Cat_3','Cat_7','Cat_11','Cat_19') ORDER BY category, id");
        Assert.Contains(explain, r => r.Any(c => c == "OpenIndex") &&
                                      r.Any(c => c.Contains("idx_products_category", StringComparison.OrdinalIgnoreCase)));
        Assert.DoesNotContain(explain, r => r.Any(c => c == "SorterOpen"));
    }

    [Fact]
    public void GroupByQueries_WorkCorrectly()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1 (id INTEGER, category TEXT, val INTEGER)");
        DbHelper.Exec(_conn, @"
                INSERT INTO t1 VALUES 
                (1, 'A', 10), (2, 'A', 20), (3, 'B', 30), (4, 'B', 40)");

        var sw = Stopwatch.StartNew();
        var result = DbHelper.Query(_conn, @"
                SELECT category, COUNT(*) as cnt, SUM(val) as total
                FROM t1
                GROUP BY category
                ORDER BY category");
        sw.Stop();

        Assert.Equal(2, result.Count);
        Assert.Equal(["A", "2", "30"], result[0]);
        Assert.Equal(["B", "2", "70"], result[1]);

        _testOutputHelper.WriteLine($"✓ GROUP BY returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void OrderByAndLimit_WorkEfficiently()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1 (id INTEGER, val INTEGER)");
        for (int i = 1; i <= 100; i++)
        {
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i * 10})");
        }

        var sw = Stopwatch.StartNew();
        var result = DbHelper.Query(_conn, @"
                SELECT id, val FROM t1
                WHERE val > 500
                ORDER BY val DESC
                LIMIT 5");
        sw.Stop();

        Assert.Equal(5, result.Count);
        Assert.Equal(["100", "1000"], result[0]);
        Assert.Equal(["99", "990"], result[1]);
        Assert.Equal(["98", "980"], result[2]);

        _testOutputHelper.WriteLine($"✓ ORDER BY + LIMIT returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void ComplexQuery_WithMultipleOptimizations()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, dept_id INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE departments (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, user_id INTEGER, amount REAL)");

        DbHelper.Exec(_conn, "INSERT INTO departments VALUES (1, 'Sales'), (2, 'Support')");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'Alice', 1), (2, 'Bob', 1), (3, 'Charlie', 2)");
        DbHelper.Exec(_conn,
            "INSERT INTO sales VALUES (1, 1, 100.0), (2, 1, 200.0), (3, 2, 150.0), (4, 3, 300.0), (5, 3, 250.0)");

        var sw = Stopwatch.StartNew();
        var result = DbHelper.Query(_conn, @"
                SELECT 
                    d.name as dept,
                    COUNT(*) as sale_count,
                    SUM(s.amount) as total_sales
                FROM users u
                INNER JOIN departments d ON u.dept_id = d.id
                INNER JOIN sales s ON u.id = s.user_id
                GROUP BY d.name
                HAVING COUNT(*) >= 2
                ORDER BY total_sales DESC");
        sw.Stop();

        Assert.True(result.Count >= 1);
        _testOutputHelper.WriteLine($"✓ Complex query returned {result.Count} row(s) in {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void SelfJoin_OptimizationDetected()
    {
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT, manager_id INTEGER)");
        DbHelper.Exec(_conn, @"
                INSERT INTO emp VALUES 
                (1, 'Alice', NULL),
                (2, 'Bob', 1),
                (3, 'Charlie', 1),
                (4, 'Diana', 2),
                (5, 'Eve', 2)");

        var sw = Stopwatch.StartNew();

        var result = DbHelper.Query(_conn, @"
                SELECT 
                    e1.name as employee_name,
                    e2.name as manager_name
                FROM emp e1
                LEFT JOIN emp e2 ON e1.manager_id = e2.id
                WHERE e1.manager_id IS NOT NULL
                ORDER BY e1.name");

        sw.Stop();

        Assert.Equal(4, result.Count);
        Assert.Equal(["Bob", "Alice"], result[0]);
        Assert.Equal(["Charlie", "Alice"], result[1]);
        Assert.Equal(["Diana", "Bob"], result[2]);
        Assert.Equal(["Eve", "Bob"], result[3]);

        _testOutputHelper.WriteLine($"✓ Self-join query returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
        _testOutputHelper.WriteLine($"  Employee → Manager relationships:");
        foreach (var row in result)
        {
            System.Console.WriteLine($"    {row[0]} → {row[1]}");
        }
    }


    [Fact]
    public void UnionAll_Streams_Results_Without_Ephemeral_Table()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1 (id INTEGER, value TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE t2 (id INTEGER, value TEXT)");

        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (1, 'a'), (2, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO t2 VALUES (3, 'c'), (4, 'd')");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, value FROM t1 UNION ALL SELECT id, value FROM t2";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, string)>();
        while (reader.Read())
        {
            results.Add((reader.GetInt32(0), reader.GetString(1)));
        }

        Assert.Equal(4, results.Count);
        Assert.Equal((1, "a"), results[0]);
        Assert.Equal((2, "b"), results[1]);
        Assert.Equal((3, "c"), results[2]);
        Assert.Equal((4, "d"), results[3]);
    }

    [Fact]
    public void UnionAll_With_Limit_Streams_Correct_Count()
    {
        DbHelper.Exec(_conn, "CREATE TABLE a (n INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE b (n INTEGER)");

        DbHelper.Exec(_conn, "INSERT INTO a VALUES (1), (2), (3)");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES (4), (5), (6)");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT n FROM a UNION ALL SELECT n FROM b LIMIT 4";
        using var reader = cmd.ExecuteReader();

        var results = new List<int>();
        while (reader.Read())
            results.Add(reader.GetInt32(0));

        Assert.Equal(4, results.Count);
        Assert.Equal(new[] { 1, 2, 3, 4 }, results);
    }

    [Fact]
    public void UnionAll_With_Offset_Streams_Correctly()
    {
        DbHelper.Exec(_conn, "CREATE TABLE x (n INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE y (n INTEGER)");

        DbHelper.Exec(_conn, "INSERT INTO x VALUES (10), (20)");
        DbHelper.Exec(_conn, "INSERT INTO y VALUES (30), (40), (50)");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT n FROM x UNION ALL SELECT n FROM y LIMIT 3 OFFSET 1";
        using var reader = cmd.ExecuteReader();

        var results = new List<int>();
        while (reader.Read())
            results.Add(reader.GetInt32(0));

        Assert.Equal(3, results.Count);
        Assert.Equal(new[] { 20, 30, 40 }, results);
    }

    [Fact]
    public void UnionAll_RowidRanges_StreamWithoutSubqueriesOrEphemeralRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 10), (2, 20), (3, 30), (4, 40)");

        var rows = DbHelper.Column(_conn,
            "SELECT id FROM bench WHERE id < 3 UNION ALL SELECT id FROM bench WHERE id >= 3 AND id < 5");
        Assert.Equal(["1", "2", "3", "4"], rows);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id FROM bench WHERE id < 3 UNION ALL SELECT id FROM bench WHERE id >= 3 AND id < 5",
            col: 1);
        Assert.Contains("RowidRangeResult", opcodes);
        Assert.DoesNotContain("SubQueryEval", opcodes);
        Assert.DoesNotContain("OpenEphemeral", opcodes);
    }

    [Fact]
    public void UnionDistinct_IntegerColumn_StreamsWithoutSubqueriesOrEphemeralRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup (category INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 1), (2, 2), (3, 1), (4, 3)");
        DbHelper.Exec(_conn, "INSERT INTO lookup VALUES (2), (4)");

        var rows = DbHelper.Column(_conn,
            "SELECT category FROM bench WHERE id < 4 UNION SELECT category FROM lookup")
            .OrderBy(x => x)
            .ToArray();
        Assert.Equal(["1", "2", "4"], rows);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category FROM bench WHERE id < 4 UNION SELECT category FROM lookup",
            col: 1);
        Assert.DoesNotContain("SubQueryEval", opcodes);
        Assert.DoesNotContain("OpenEphemeral", opcodes);
    }

    [Fact]
    public void OrderBy_Sorting_Query_Works_Correctly()
    {
        DbHelper.Exec(_conn, "CREATE TABLE data (id INTEGER, score INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO data VALUES (3, 75, 'charlie'), (1, 90, 'alice'), (2, 85, 'bob')");

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM data ORDER BY id ASC";
            using var reader = cmd.ExecuteReader();

            var results = new List<int>();
            while (reader.Read())
                results.Add(reader.GetInt32(0));

            Assert.Equal(new[] { 1, 2, 3 }, results);
        }


        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM data ORDER BY id DESC";
            using var reader = cmd.ExecuteReader();

            var results = new List<int>();
            while (reader.Read())
                results.Add(reader.GetInt32(0));

            Assert.Equal(new[] { 3, 2, 1 }, results);
        }


        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, score FROM data ORDER BY score DESC, id ASC";
            using var reader = cmd.ExecuteReader();

            var results = new List<(int, int)>();
            while (reader.Read())
                results.Add((reader.GetInt32(0), reader.GetInt32(1)));

            Assert.Equal(new[] { (1, 90), (2, 85), (3, 75) }, results);
        }
    }

    [Fact]
    public void OrderBy_With_Limit_Returns_Limited_Rows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE scores (value INTEGER)");
        for (int i = 1; i <= 10; i++)
            DbHelper.Exec(_conn, $"INSERT INTO scores VALUES ({i})");


        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM scores ORDER BY value DESC LIMIT 3";
            using var reader = cmd.ExecuteReader();

            var results = new List<int>();
            while (reader.Read())
                results.Add(reader.GetInt32(0));

            Assert.Equal(3, results.Count);
            Assert.Equal(new[] { 10, 9, 8 }, results);
        }


        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM scores ORDER BY value ASC LIMIT 3";
            using var reader = cmd.ExecuteReader();

            var results = new List<int>();
            while (reader.Read())
                results.Add(reader.GetInt32(0));

            Assert.Equal(3, results.Count);
            Assert.Equal(new[] { 1, 2, 3 }, results);
        }
    }

    [Fact]
    public void OrderBy_With_Limit_And_Offset()
    {
        DbHelper.Exec(_conn, "CREATE TABLE items (id INTEGER, priority INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, 10), (2, 20), (3, 30), (4, 40), (5, 50)");

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT priority FROM items ORDER BY priority DESC LIMIT 2 OFFSET 1";
            using var reader = cmd.ExecuteReader();

            var results = new List<int>();
            while (reader.Read())
                results.Add(reader.GetInt32(0));


            Assert.Equal(2, results.Count);
            Assert.Equal(new[] { 40, 30 }, results);
        }
    }

    [Fact]
    public void OrderBy_Null_Values_Sort_Correctly()
    {
        DbHelper.Exec(_conn, "CREATE TABLE vals (id INTEGER, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO vals VALUES (1, 'z'), (2, NULL), (3, 'a'), (4, NULL), (5, 'b')");

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM vals ORDER BY val ASC";
            using var reader = cmd.ExecuteReader();

            var results = new List<int>();
            while (reader.Read())
                results.Add(reader.GetInt32(0));

            Assert.Equal(5, results.Count);
            Assert.True(results[0] == 2 || results[0] == 4);
            Assert.True(results[1] == 2 || results[1] == 4);
        }
    }

    [Fact]
    public void ExternalSorter_DetectsWhen_Should_Use()
    {
        bool result1 = ExternalSorter.ShouldUseExternalSort(
            estimatedRows: 100_000,
            limit: 10,
            avgRowSize: 240
        );
        Assert.True(result1, "Should use external sort for 100K rows with LIMIT 10");

        bool result2 = ExternalSorter.ShouldUseExternalSort(
            estimatedRows: 100_000,
            limit: null,
            avgRowSize: 240
        );
        Assert.False(result2, "Should skip external sort when no LIMIT");

        bool result3 = ExternalSorter.ShouldUseExternalSort(
            estimatedRows: 100_000,
            limit: 1_000_000,
            avgRowSize: 240
        );
        Assert.False(result3, "Should skip external sort when LIMIT > 100K");

        bool result4 = ExternalSorter.ShouldUseExternalSort(
            estimatedRows: 1_000,
            limit: 10,
            avgRowSize: 240
        );
        Assert.False(result4, "Should skip external sort for small datasets (<10MB)");
    }

    [Fact]
    public void ExternalSorter_Optimal_Heap_Size()
    {
        var heap1 = ExternalSorter.GetOptimalHeapSize(10);
        Assert.Equal(10, heap1);

        var heap2 = ExternalSorter.GetOptimalHeapSize(5_000);
        Assert.Equal(10_000, heap2);

        var heap3 = ExternalSorter.GetOptimalHeapSize(50_000);
        Assert.Equal(50_000, heap3);
    }

    [Fact]
    public void ExternalSorter_Comparators_Ascending_vs_Descending()
    {
        var asc = ExternalSorter.CreateAscendingComparator(0);
        var desc = ExternalSorter.CreateDescendingComparator(0);

        var row1 = new object[] { 10 };
        var row2 = new object[] { 20 };

        Assert.True(asc(row1, row2) < 0);
        Assert.True(desc(row1, row2) > 0);

        var row3 = new object[] { "apple" };
        var row4 = new object[] { "zebra" };

        Assert.True(asc(row3, row4) < 0);
        Assert.True(desc(row3, row4) > 0);
    }

    [Fact]
    public void ExternalSorter_Cost_Benefit_Analysis()
    {
        bool result1 = ExternalSorter.IsCostBeneficial(
            estimatedRows: 100_000,
            limit: 10,
            baselineMs: 25
        );
        Assert.False(result1, "Fast queries shouldn't be optimized (overhead > benefit)");

        bool result2 = ExternalSorter.IsCostBeneficial(
            estimatedRows: 100_000,
            limit: 10,
            baselineMs: 150
        );
        Assert.True(result2, "Slow queries should be optimized (benefit > overhead)");

        bool result3 = ExternalSorter.IsCostBeneficial(
            estimatedRows: 100_000,
            limit: null,
            baselineMs: 150
        );
        Assert.False(result3, "Queries without LIMIT can't use Top-K optimization");

        bool result4 = ExternalSorter.IsCostBeneficial(
            estimatedRows: 100_000,
            limit: 200_000,
            baselineMs: 150
        );
        Assert.False(result4, "Large LIMIT provides minimal savings");
    }

    [Fact]
    public void ExternalSorter_Integration_OrderBy_With_Limit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER, price REAL)");

        for (int i = 1; i <= 100; i++)
        {
            DbHelper.Exec(_conn, $"INSERT INTO products VALUES ({i}, {i * 1.5})");
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, price FROM products ORDER BY price DESC LIMIT 10";
            using var reader = cmd.ExecuteReader();

            var results = new List<(int, double)>();
            while (reader.Read())
            {
                results.Add((
                    reader.GetInt32(0),
                    reader.GetDouble(1)
                ));
            }

            Assert.Equal(10, results.Count);

            for (int i = 1; i < results.Count; i++)
            {
                Assert.True(results[i - 1].Item2 >= results[i].Item2,
                    $"Results not sorted: {results[i - 1].Item2} < {results[i].Item2}");
            }

            Assert.Equal(150.0, results[0].Item2);
        }
    }

    [Fact]
    public void ExternalSorter_Integration_SelectCompiler_Marks_Sorts()
    {
        DbHelper.Exec(_conn, "CREATE TABLE test_table (id INTEGER, value TEXT)");
        for (int i = 1; i <= 100; i++)
        {
            DbHelper.Exec(_conn, $"INSERT INTO test_table VALUES ({i}, 'value_{i}')");
        }

        var parser = new Parser("SELECT * FROM test_table ORDER BY value DESC LIMIT 100");
        var stmts = parser.ParseAll();
        Assert.NotEmpty(stmts);

        var selectStmt = stmts[0] as Select;
        Assert.NotNull(selectStmt);
        Assert.NotNull(selectStmt.OrderBy);
        Assert.NotNull(selectStmt.Limit);

        var schema = new DatabaseSchema();
        var tableInfo = new TableInfo
        {
            Name = "test_table",
            Columns = new List<ColumnInfo>
            {
                new ColumnInfo { Name = "id", TypeName = "INTEGER", Index = 0 },
                new ColumnInfo { Name = "value", TypeName = "TEXT", Index = 1 }
            }
        };
        schema.AddTable(tableInfo);

        var compiled = SelectCompiler.Compile(selectStmt, schema);
        Assert.NotNull(compiled);

        var vdbe = compiled.Vdbe;
        Assert.NotNull(vdbe.SortMetadata);
        var sortMeta = Assert.Single(vdbe.SortMetadata.Values);
        Assert.True(sortMeta.UseExternalSort);
        Assert.Equal(100, sortMeta.Limit);
        Assert.True(sortMeta.SortDescending);
    }

    [Fact]
    public void TopKHeap_Debug_SimpleDescOrder()
    {
        var buf = new Mem[100];
        var stride = 10;

        for (int i = 0; i < 10; i++)
        {
            buf[i * stride + 0].I = (i + 1) * 10;
            buf[i * stride + 0].Flags = MemFlags.Int;
        }

        System.Console.WriteLine("Buffer initialized:");
        for (int i = 0; i < 10; i++)
        {
            _testOutputHelper.WriteLine(
                $"  buf[{i * stride + 0}].I = {buf[i * stride + 0].I} (flags={buf[i * stride + 0].Flags})");
        }

        var desc = new bool[] { true };
        var heap = new TopKHeap(
            k: 3,
            bufGetter: () => buf,
            strideGetter: () => stride,
            nOrderBy: 1,
            desc: desc,
            collations: null
        );

        _testOutputHelper.WriteLine("Adding rows 0-9 to heap (K=3, DESC):");
        for (int i = 0; i < 10; i++)
        {
            bool added = heap.TryAddRow(i);
            long price = buf[i * stride + 0].I;
            _testOutputHelper.WriteLine($"  Row {i} (price={price}): {(added ? "ADDED" : "NOT IN TOP-K")}");
        }

        var sorted = heap.ExtractSorted();

        _testOutputHelper.WriteLine($"\nExtracted {sorted.Length} rows:");
        for (int i = 0; i < sorted.Length; i++)
        {
            int rowIdx = sorted[i];
            long price = buf[rowIdx * stride + 0].I;
            _testOutputHelper.WriteLine($"  Position {i}: Row {rowIdx} (price={price})");
        }

        Assert.Equal(3, sorted.Length);

        var prices = new List<long>();
        for (int i = 0; i < sorted.Length; i++)
        {
            long price = buf[sorted[i] * stride + 0].I;
            prices.Add(price);
        }

        for (int i = 1; i < prices.Count; i++)
        {
            Assert.True(prices[i - 1] >= prices[i],
                $"Not in DESC order: prices[{i - 1}]={prices[i - 1]} >= prices[{i}]={prices[i]}");
        }

        Assert.Equal(100, prices[0]);
        Assert.Equal(90, prices[1]);
        Assert.Equal(80, prices[2]);
    }

    [Fact]
    public void TopKHeap_Debug_SimpleAscOrder()
    {
        var buf = new Mem[100];
        var stride = 10;

        for (int i = 0; i < 10; i++)
        {
            buf[i * stride + 0].I = (i + 1) * 10;
            buf[i * stride + 0].Flags = MemFlags.Int;
        }

        _testOutputHelper.WriteLine("Buffer initialized:");
        for (int i = 0; i < 10; i++)
        {
            _testOutputHelper.WriteLine(
                $"  buf[{i * stride + 0}].I = {buf[i * stride + 0].I} (flags={buf[i * stride + 0].Flags})");
        }

        var desc = new bool[] { false };
        var heap = new TopKHeap(
            k: 3,
            bufGetter: () => buf,
            strideGetter: () => stride,
            nOrderBy: 1,
            desc: desc,
            collations: null
        );

        _testOutputHelper.WriteLine("Adding rows 0-9 to heap (K=3, ASC):");
        for (int i = 0; i < 10; i++)
        {
            bool added = heap.TryAddRow(i);
            long price = buf[i * stride + 0].I;
            _testOutputHelper.WriteLine($"  Row {i} (price={price}): {(added ? "ADDED" : "NOT IN TOP-K")}");
        }

        var sorted = heap.ExtractSorted();

        _testOutputHelper.WriteLine($"\nExtracted {sorted.Length} rows:");
        for (int i = 0; i < sorted.Length; i++)
        {
            int rowIdx = sorted[i];
            long price = buf[rowIdx * stride + 0].I;
            _testOutputHelper.WriteLine($"  Position {i}: Row {rowIdx} (price={price})");
        }

        Assert.Equal(3, sorted.Length);

        var prices = new List<long>();
        for (int i = 0; i < sorted.Length; i++)
        {
            long price = buf[sorted[i] * stride + 0].I;
            prices.Add(price);
        }

        for (int i = 1; i < prices.Count; i++)
        {
            Assert.True(prices[i - 1] <= prices[i],
                $"Not in ASC order: prices[{i - 1}]={prices[i - 1]} <= prices[{i}]={prices[i]}");
        }

        Assert.Equal(10, prices[0]);
        Assert.Equal(20, prices[1]);
        Assert.Equal(30, prices[2]);
    }

    [Fact]
    public void QueryOptimizer_Pushes_Derived_Aggregate_Filter_Into_Having()
    {
        var sql = @"
            SELECT c.id, c.region, s.order_total
            FROM customers c
            JOIN (SELECT customer_id, SUM(total) as order_total FROM orders GROUP BY customer_id) s
                 ON c.id = s.customer_id
            WHERE s.order_total > 1000
            LIMIT 500";

        var select = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var optimized = QueryOptimizer.Optimize(select);

        Assert.Null(optimized.Where);
        Assert.Null(optimized.From[1].SubSelect);
        Assert.Equal("orders", optimized.From[1].TableName, ignoreCase: true);
        Assert.NotNull(optimized.Having);
        Assert.Contains("SUM(total)", StatementSerializer.ExprToSql(optimized.Having!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryOptimizer_Flattens_Aggregate_Derived_Join()
    {
        var sql = @"
            SELECT c.id, c.region, s.order_total
            FROM customers c
            JOIN (SELECT customer_id, SUM(total) as order_total FROM orders GROUP BY customer_id) s
                 ON c.id = s.customer_id
            WHERE s.order_total > 1000
            LIMIT 500";

        var select = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var optimized = QueryOptimizer.Optimize(select);

        Assert.Equal(2, optimized.From.Count);
        Assert.Null(optimized.From[1].SubSelect);
        Assert.Equal("orders", optimized.From[1].TableName, ignoreCase: true);
        Assert.NotNull(optimized.GroupBy);
        Assert.NotNull(optimized.Having);
        Assert.Contains("SUM(total)", StatementSerializer.ExprToSql(optimized.Having!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Aggregate_Derived_Join_Flattening_Preserves_Result()
    {
        DbHelper.Exec(_conn, "CREATE TABLE customers (id INTEGER PRIMARY KEY, region TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, total REAL)");
        DbHelper.Exec(_conn, "INSERT INTO customers VALUES (1, 'east'), (2, 'west'), (3, 'north')");
        DbHelper.Exec(_conn, @"
            INSERT INTO orders VALUES
            (1, 1, 600.0), (2, 1, 700.0),
            (3, 2, 300.0), (4, 2, 400.0),
            (5, 3, 1500.0)");

        var rows = DbHelper.Query(_conn, @"
            SELECT c.id, c.region, s.order_total
            FROM customers c
            JOIN (SELECT customer_id, SUM(total) as order_total FROM orders GROUP BY customer_id) s
                 ON c.id = s.customer_id
            WHERE s.order_total > 1000
            ORDER BY c.id");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["1", "east", "1300.0"], rows[0]);
        Assert.Equal(["3", "north", "1500.0"], rows[1]);
    }

    [Fact]
    public void QueryOptimizer_Pushes_Unqualified_Derived_Filter_Into_Having()
    {
        var sql = @"
            SELECT category, avg_price, product_count
            FROM (SELECT category, AVG(price) as avg_price, COUNT(*) as product_count
                  FROM products GROUP BY category) sub
            WHERE product_count > 50
            ORDER BY avg_price DESC";

        var select = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var optimized = QueryOptimizer.Optimize(select);

        Assert.Single(optimized.From);
        Assert.Null(optimized.From[0].SubSelect);
        Assert.Null(optimized.Where);
        Assert.NotNull(optimized.Having);
        Assert.Contains("COUNT(*)", StatementSerializer.ExprToSql(optimized.Having!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryOptimizer_Flattens_Simple_Derived_Table()
    {
        var sql = @"
            SELECT sub.customer_id, sub.total
            FROM (SELECT customer_id, total FROM orders WHERE total > 10) sub
            WHERE sub.total < 100";

        var select = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var optimized = QueryOptimizer.Optimize(select);
        var from = Assert.Single(optimized.From);

        Assert.Null(from.SubSelect);
        Assert.Equal("orders", from.TableName, ignoreCase: true);
        Assert.NotNull(optimized.Where);

        var whereSql = StatementSerializer.ExprToSql(optimized.Where!);
        Assert.Contains("total > 10", whereSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("total < 100", whereSql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryOptimizer_Inlines_SingleUse_Simple_Cte()
    {
        var sql = @"
            WITH cheap AS (SELECT id, name, price FROM products WHERE price < 30)
            SELECT * FROM cheap ORDER BY price LIMIT 500";

        var select = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var optimized = QueryOptimizer.Optimize(select);
        var from = Assert.Single(optimized.From);

        Assert.Null(optimized.Ctes);
        Assert.Null(from.SubSelect);
        Assert.Equal("products", from.TableName, ignoreCase: true);
        Assert.NotNull(optimized.Where);
        Assert.Contains("price < 30", StatementSerializer.ExprToSql(optimized.Where!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SingleUse_Cte_Inlining_Preserves_Result()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT, price REAL)");
        DbHelper.Exec(_conn, @"
            INSERT INTO products VALUES
            (1, 'a', 10.0), (2, 'b', 40.0), (3, 'c', 20.0), (4, 'd', 5.0)");

        var rows = DbHelper.Query(_conn, @"
            WITH cheap AS (SELECT id, name, price FROM products WHERE price < 30)
            SELECT id, name FROM cheap ORDER BY price LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["4", "d"], rows[0]);
        Assert.Equal(["1", "a"], rows[1]);
    }

    [Fact]
    public void RecursiveCte_WithSingleUseConsumer_ReusesMaterializedProducer()
    {
        const string sql = @"
            WITH RECURSIVE numbers(n) AS (
                SELECT 1
                UNION ALL
                SELECT n + 1 FROM numbers WHERE n < 1000
            ),
            squares AS (
                SELECT n, n * n AS square FROM numbers
            )
            SELECT SUM(square) FROM squares";

        Assert.Equal("333833500", DbHelper.Scalar(_conn, sql));

        var opcodes = DbHelper.Column(_conn, "EXPLAIN " + sql, col: 1);
        Assert.DoesNotContain("SubQueryEval", opcodes);
    }

    [Fact]
    public void CountStar_WithIndexedWhere_UsesIndexOnlyCountLoop()
    {
        DbHelper.Exec(_conn, "CREATE TABLE metrics (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_metrics_amount ON metrics(amount)");
        DbHelper.Exec(_conn, @"
            INSERT INTO metrics VALUES
            (1, 100), (2, 500), (3, 501), (4, 750), (5, NULL), (6, 1000)");

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM metrics WHERE amount > 500");
        Assert.Equal(3L, Convert.ToInt64(count));

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT COUNT(*) FROM metrics WHERE amount > 500",
            col: 1);

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGT", opcodes);
        Assert.Contains("IndexCountRange", opcodes);
        Assert.DoesNotContain("Column", opcodes);
        Assert.DoesNotContain("AggStep", opcodes);
    }

    [Fact]
    public void CountStar_OverInlinedCte_WithIndexedWhere_UsesIndexOnlyCountLoop()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_amount ON bench(amount)");
        DbHelper.Exec(_conn, @"
            INSERT INTO bench VALUES
            (1, 100), (2, 500), (3, 501), (4, 750), (5, NULL), (6, 1000)");

        var count = DbHelper.Scalar(_conn, @"
            WITH hot AS (SELECT id, amount FROM bench WHERE amount > 500)
            SELECT COUNT(*) FROM hot");
        Assert.Equal(3L, Convert.ToInt64(count));

        var opcodes = DbHelper.Column(_conn, @"
            EXPLAIN
            WITH hot AS (SELECT id, amount FROM bench WHERE amount > 500)
            SELECT COUNT(*) FROM hot",
            col: 1);

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGT", opcodes);
        Assert.Contains("IndexCountRange", opcodes);
        Assert.DoesNotContain("SubQueryEval", opcodes);
        Assert.DoesNotContain("OpenEphemeral", opcodes);
        Assert.DoesNotContain("AggStep", opcodes);
    }

    [Fact]
    public void GroupBy_CountAndSum_UsesCoveringIndexAggregate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        DbHelper.Exec(_conn, @"
            INSERT INTO bench VALUES
            (1, 1, 10), (2, 1, 20), (3, 2, 7), (4, 2, NULL), (5, 3, NULL)");

        var rows = DbHelper.Query(_conn,
            "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category ORDER BY category");

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "2", "30"], rows[0]);
        Assert.Equal(["2", "2", "7"], rows[1]);
        Assert.Equal(["3", "1", "null"], rows[2]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category",
            col: 1);

        Assert.Contains("GroupIndexCountSum", opcodes);
        Assert.DoesNotContain("GroupAggStep", opcodes);
        Assert.DoesNotContain("AggStep", opcodes);
    }

    [Fact]
    public void GroupBy_CoveringIndex_RefreshesMirrorAfterUnrelatedSchemaChange()
    {
        DbHelper.Exec(_conn,
            "CREATE TABLE bench_stale(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn,
            "CREATE INDEX idx_bench_stale_category_amount ON bench_stale(category, amount)");
        DbHelper.Exec(_conn, @"
            INSERT INTO bench_stale VALUES
            (1, 1, 10), (2, 1, 20), (3, 2, 7), (4, 2, 8)");

        DbHelper.Exec(_conn, "CREATE TABLE unrelated(id INTEGER PRIMARY KEY, note TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_unrelated_note ON unrelated(note)");

        var rows = DbHelper.Query(_conn,
            "SELECT category, COUNT(*), SUM(amount) FROM bench_stale GROUP BY category ORDER BY category");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["1", "2", "30"], rows[0]);
        Assert.Equal(["2", "2", "15"], rows[1]);
    }

    [Fact]
    public void Simple_Derived_Table_Flattening_Preserves_Join_Result()
    {
        DbHelper.Exec(_conn, "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, total INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO customers VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, "INSERT INTO orders VALUES (1, 1, 50), (2, 1, 120), (3, 2, 80), (4, 3, 200)");

        var rows = DbHelper.Query(_conn, @"
            SELECT c.name, sub.total
            FROM customers c
            JOIN (SELECT customer_id, total FROM orders WHERE total >= 80) sub
                 ON c.id = sub.customer_id
            WHERE sub.total < 150
            ORDER BY sub.total");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["b", "80"], rows[0]);
        Assert.Equal(["a", "120"], rows[1]);
    }

    [Fact]
    public void QueryOptimizer_Collapses_Single_Derived_Aggregate_Wrapper()
    {
        var sql = @"
            SELECT category, avg_price, product_count
            FROM (SELECT category, AVG(price) as avg_price, COUNT(*) as product_count
                  FROM products GROUP BY category) sub
            WHERE product_count > 50
            ORDER BY avg_price DESC";

        var select = Assert.IsType<Select>(new Parser(sql).ParseOne());
        var optimized = QueryOptimizer.Optimize(select);

        Assert.Single(optimized.From);
        Assert.Null(optimized.From[0].SubSelect);
        Assert.Equal("products", optimized.From[0].TableName, ignoreCase: true);
        Assert.NotNull(optimized.GroupBy);
        Assert.NotNull(optimized.Having);
        Assert.NotNull(optimized.OrderBy);
        Assert.Contains("COUNT(*)", StatementSerializer.ExprToSql(optimized.Having!), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Aggregate_Derived_Wrapper_Collapse_Preserves_Result()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT, price REAL)");
        DbHelper.Exec(_conn, @"
            INSERT INTO products VALUES
            (1, 'A', 10.0), (2, 'A', 20.0), (3, 'A', 30.0),
            (4, 'B', 100.0), (5, 'B', 110.0), (6, 'B', 120.0),
            (7, 'C', 5.0), (8, 'C', 15.0)");

        var rows = DbHelper.Query(_conn, @"
            SELECT category, avg_price, product_count
            FROM (SELECT category, AVG(price) as avg_price, COUNT(*) as product_count
                  FROM products GROUP BY category) sub
            WHERE product_count >= 3
            ORDER BY avg_price DESC");

        Assert.Equal(2, rows.Count);
        Assert.Equal("B", rows[0][0]);
        Assert.Equal(110.0, double.Parse(rows[0][1], CultureInfo.InvariantCulture));
        Assert.Equal("3", rows[0][2]);
        Assert.Equal("A", rows[1][0]);
        Assert.Equal(20.0, double.Parse(rows[1][1], CultureInfo.InvariantCulture));
        Assert.Equal("3", rows[1][2]);
    }

    [Fact]
    public void AggregateQuery_WithOrderByAndLimit_RespectsLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales (category TEXT, amount INTEGER)");
        DbHelper.Exec(_conn, @"
            INSERT INTO sales VALUES
            ('A', 10), ('A', 15),
            ('B', 100), ('B', 25),
            ('C', 30), ('C', 35)");

        var rows = DbHelper.Query(_conn, @"
            SELECT category, SUM(amount) AS total
            FROM sales
            GROUP BY category
            ORDER BY total DESC
            LIMIT 1");

        Assert.Single(rows);
        Assert.Equal(["B", "125"], rows[0]);
    }

    [Fact]
    public void AggregateQuery_WithHavingAndLimit_RespectsLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales2 (category TEXT, amount INTEGER)");
        DbHelper.Exec(_conn, @"
            INSERT INTO sales2 VALUES
            ('A', 10), ('A', 15),
            ('B', 100), ('B', 25),
            ('C', 30), ('C', 35)");

        var rows = DbHelper.Query(_conn, @"
            SELECT category, SUM(amount) AS total
            FROM sales2
            GROUP BY category
            HAVING SUM(amount) > 20
            LIMIT 1");

        Assert.Single(rows);
    }
}
