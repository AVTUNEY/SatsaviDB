using System;
using System.Diagnostics;
using Xunit;
using SatsaviDB;

namespace SatsaviDB.Tests;

public class QueryOptimizationTests
{
    [Fact]
    public void QueryOptimizer_BasicJoinQuery()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            // Setup
            DbHelper.Exec(conn, "CREATE TABLE t1 (id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "CREATE TABLE t2 (ref_id INTEGER, score INTEGER)");
            
            DbHelper.Exec(conn, "INSERT INTO t1 VALUES (1, 'a'), (2, 'b'), (3, 'c')");
            DbHelper.Exec(conn, "INSERT INTO t2 VALUES (1, 50), (2, 60), (3, 70)");

            var sw = Stopwatch.StartNew();
            var result = DbHelper.Query(conn, @"
                SELECT t1.id, t1.name, t2.score 
                FROM t1 
                INNER JOIN t2 ON t1.id = t2.ref_id
                WHERE t2.score > 55
                ORDER BY t2.score DESC");
            sw.Stop();

            // Verify correctness
            Assert.Equal(2, result.Count); // Should have 2 rows (scores 70, 60)
            Assert.Equal(["3", "c", "70"], result[0]); // First row: score 70
            Assert.Equal(["2", "b", "60"], result[1]); // Second row: score 60

            System.Console.WriteLine($"✓ JOIN query returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
            System.Console.WriteLine($"  Row 1: {string.Join(", ", result[0])}");
            System.Console.WriteLine($"  Row 2: {string.Join(", ", result[1])}");
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>
    /// TEST 2: Basic Query Functionality After Optimizer Integration
    /// 
    /// WHAT WE'RE TESTING:
    /// That basic queries still work correctly after optimizer integration.
    /// This ensures we didn't break anything with our changes.
    /// </summary>
    [Fact]
    public void BasicQueries_StillWorkAfterOptimization()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE t1 (id INTEGER PRIMARY KEY, val INTEGER)");
            DbHelper.Exec(conn, "INSERT INTO t1 VALUES (1, 10), (2, 20), (3, 30)");

            // Test 1: SELECT COUNT
            var countResult = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t1");
            Assert.Equal("3", countResult);
            System.Console.WriteLine($"✓ SELECT COUNT(*) returned {countResult}");

            // Test 2: WHERE clause
            var whereResult = DbHelper.Query(conn, "SELECT val FROM t1 WHERE val > 15 ORDER BY val");
            Assert.Equal(2, whereResult.Count);
            Assert.Equal(["20"], whereResult[0]);
            Assert.Equal(["30"], whereResult[1]);
            System.Console.WriteLine($"✓ WHERE clause returned {whereResult.Count} rows");

            // Test 3: Aggregate functions
            var avgResult = DbHelper.Scalar(conn, "SELECT AVG(val) FROM t1");
            Assert.Equal("20.0", avgResult);  // (10 + 20 + 30) / 3 = 20 (returns as REAL)
            System.Console.WriteLine($"✓ AVG function returned {avgResult}");
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>
    /// TEST 3: GROUP BY and Aggregates After Optimization
    /// 
    /// WHAT WE'RE TESTING:
    /// That GROUP BY queries work correctly and efficiently after optimization.
    /// The optimizer should recognize that aggregates can be optimized.
    /// </summary>
    [Fact]
    public void GroupByQueries_WorkCorrectly()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE t1 (id INTEGER, category TEXT, val INTEGER)");
            DbHelper.Exec(conn, @"
                INSERT INTO t1 VALUES 
                (1, 'A', 10), (2, 'A', 20), (3, 'B', 30), (4, 'B', 40)");

            var sw = Stopwatch.StartNew();
            var result = DbHelper.Query(conn, @"
                SELECT category, COUNT(*) as cnt, SUM(val) as total
                FROM t1
                GROUP BY category
                ORDER BY category");
            sw.Stop();

            // Verify correctness
            Assert.Equal(2, result.Count);
            Assert.Equal(["A", "2", "30"], result[0]);  // A: 2 rows, sum 30
            Assert.Equal(["B", "2", "70"], result[1]);  // B: 2 rows, sum 70

            System.Console.WriteLine($"✓ GROUP BY returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
            System.Console.WriteLine($"  Category A: {result[0][1]} rows, sum {result[0][2]}");
            System.Console.WriteLine($"  Category B: {result[1][1]} rows, sum {result[1][2]}");
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>
    /// TEST 4: ORDER BY and LIMIT After Optimization
    /// 
    /// WHAT WE'RE TESTING:
    /// That ORDER BY and LIMIT work efficiently, demonstrating that
    /// sorting optimizations can be applied correctly.
    /// </summary>
    [Fact]
    public void OrderByAndLimit_WorkEfficiently()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE t1 (id INTEGER, val INTEGER)");
            for (int i = 1; i <= 100; i++)
            {
                DbHelper.Exec(conn, $"INSERT INTO t1 VALUES ({i}, {i * 10})");
            }

            var sw = Stopwatch.StartNew();
            var result = DbHelper.Query(conn, @"
                SELECT id, val FROM t1
                WHERE val > 500
                ORDER BY val DESC
                LIMIT 5");
            sw.Stop();

            // Verify correctness: should return 5 rows with highest values
            Assert.Equal(5, result.Count);
            Assert.Equal(["100", "1000"], result[0]); // 100 * 10 = 1000
            Assert.Equal(["99", "990"], result[1]);   // 99 * 10 = 990
            Assert.Equal(["98", "980"], result[2]);   // 98 * 10 = 980

            System.Console.WriteLine($"✓ ORDER BY + LIMIT returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
            System.Console.WriteLine($"  Top value: {result[0][1]}");
            System.Console.WriteLine($"  Bottom value: {result[4][1]}");
        }
        finally
        {
            conn.Dispose();
        }
    }

    /// <summary>
    /// TEST 5: Complex Query With Multiple Optimizations
    /// 
    /// WHAT WE'RE TESTING:
    /// A complex query that should trigger multiple optimizations:
    /// - JOIN optimization
    /// - Aggregate hoisting
    /// - WHERE predicate pushdown (if implemented)
    /// </summary>
    [Fact]
    public void ComplexQuery_WithMultipleOptimizations()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            // Setup schema - separate CREATE TABLE calls
            DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, dept_id INTEGER)");
            DbHelper.Exec(conn, "CREATE TABLE departments (id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, user_id INTEGER, amount REAL)");

            // Populate data
            DbHelper.Exec(conn, "INSERT INTO departments VALUES (1, 'Sales'), (2, 'Support')");
            DbHelper.Exec(conn, "INSERT INTO users VALUES (1, 'Alice', 1), (2, 'Bob', 1), (3, 'Charlie', 2)");
            DbHelper.Exec(conn, "INSERT INTO sales VALUES (1, 1, 100.0), (2, 1, 200.0), (3, 2, 150.0), (4, 3, 300.0), (5, 3, 250.0)");

            var sw = Stopwatch.StartNew();
            var result = DbHelper.Query(conn, @"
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

            // Verify correctness
            Assert.True(result.Count >= 1);
            System.Console.WriteLine($"✓ Complex query returned {result.Count} row(s) in {sw.ElapsedMilliseconds}ms");
            
            foreach (var row in result)
            {
                System.Console.WriteLine($"  {row[0]}: {row[1]} sales, total {row[2]}");
            }
        }
        finally
        {
            conn.Dispose();
        }
    }
}
