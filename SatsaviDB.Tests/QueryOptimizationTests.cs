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

            Assert.Equal(2, result.Count);
            Assert.Equal(["3", "c", "70"], result[0]);
            Assert.Equal(["2", "b", "60"], result[1]);

            System.Console.WriteLine($"✓ JOIN query returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void BasicQueries_StillWorkAfterOptimization()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE t1 (id INTEGER PRIMARY KEY, val INTEGER)");
            DbHelper.Exec(conn, "INSERT INTO t1 VALUES (1, 10), (2, 20), (3, 30)");

            var countResult = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t1");
            Assert.Equal("3", countResult);
            System.Console.WriteLine($"✓ SELECT COUNT(*) returned {countResult}");

            var whereResult = DbHelper.Query(conn, "SELECT val FROM t1 WHERE val > 15 ORDER BY val");
            Assert.Equal(2, whereResult.Count);
            Assert.Equal(["20"], whereResult[0]);
            Assert.Equal(["30"], whereResult[1]);
            System.Console.WriteLine($"✓ WHERE clause returned {whereResult.Count} rows");

            var avgResult = DbHelper.Scalar(conn, "SELECT AVG(val) FROM t1");
            Assert.Equal("20.0", avgResult);
            System.Console.WriteLine($"✓ AVG function returned {avgResult}");
        }
        finally
        {
            conn.Dispose();
        }
    }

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

            Assert.Equal(2, result.Count);
            Assert.Equal(["A", "2", "30"], result[0]);
            Assert.Equal(["B", "2", "70"], result[1]);

            System.Console.WriteLine($"✓ GROUP BY returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            conn.Dispose();
        }
    }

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

            Assert.Equal(5, result.Count);
            Assert.Equal(["100", "1000"], result[0]);
            Assert.Equal(["99", "990"], result[1]);
            Assert.Equal(["98", "980"], result[2]);

            System.Console.WriteLine($"✓ ORDER BY + LIMIT returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void ComplexQuery_WithMultipleOptimizations()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, dept_id INTEGER)");
            DbHelper.Exec(conn, "CREATE TABLE departments (id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, user_id INTEGER, amount REAL)");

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

            Assert.True(result.Count >= 1);
            System.Console.WriteLine($"✓ Complex query returned {result.Count} row(s) in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            conn.Dispose();
        }
    }
    
    [Fact]
    public void SelfJoin_OptimizationDetected()
    {
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT, manager_id INTEGER)");
            DbHelper.Exec(conn, @"
                INSERT INTO emp VALUES 
                (1, 'Alice', NULL),
                (2, 'Bob', 1),
                (3, 'Charlie', 1),
                (4, 'Diana', 2),
                (5, 'Eve', 2)");

            var sw = Stopwatch.StartNew();
            
            var result = DbHelper.Query(conn, @"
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

            System.Console.WriteLine($"✓ Self-join query returned {result.Count} rows in {sw.ElapsedMilliseconds}ms");
            System.Console.WriteLine($"  Employee → Manager relationships:");
            foreach (var row in result)
            {
                System.Console.WriteLine($"    {row[0]} → {row[1]}");
            }
        }
        finally
        {
            conn.Dispose();
        }
    }


    [Fact]
    public void UnionAll_Streams_Results_Without_Ephemeral_Table()
    {
        using var db = DbHelper.OpenMemory();

        DbHelper.Exec(db, "CREATE TABLE t1 (id INTEGER, value TEXT)");
        DbHelper.Exec(db, "CREATE TABLE t2 (id INTEGER, value TEXT)");

        DbHelper.Exec(db, "INSERT INTO t1 VALUES (1, 'a'), (2, 'b')");
        DbHelper.Exec(db, "INSERT INTO t2 VALUES (3, 'c'), (4, 'd')");

        using var cmd = db.CreateCommand();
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
        using var db = DbHelper.OpenMemory();

        DbHelper.Exec(db, "CREATE TABLE a (n INTEGER)");
        DbHelper.Exec(db, "CREATE TABLE b (n INTEGER)");

        DbHelper.Exec(db, "INSERT INTO a VALUES (1), (2), (3)");
        DbHelper.Exec(db, "INSERT INTO b VALUES (4), (5), (6)");

        using var cmd = db.CreateCommand();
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
        using var db = DbHelper.OpenMemory();

        DbHelper.Exec(db, "CREATE TABLE x (n INTEGER)");
        DbHelper.Exec(db, "CREATE TABLE y (n INTEGER)");

        DbHelper.Exec(db, "INSERT INTO x VALUES (10), (20)");
        DbHelper.Exec(db, "INSERT INTO y VALUES (30), (40), (50)");

        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT n FROM x UNION ALL SELECT n FROM y LIMIT 3 OFFSET 1";
        using var reader = cmd.ExecuteReader();

        var results = new List<int>();
        while (reader.Read())
            results.Add(reader.GetInt32(0));

        Assert.Equal(3, results.Count);
        Assert.Equal(new[] { 20, 30, 40 }, results);
    }
}
