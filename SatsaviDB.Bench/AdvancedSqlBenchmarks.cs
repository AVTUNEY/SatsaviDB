using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Diagnosers;
using SatsaviDB;
using System;
using System.Collections.Generic;

namespace SatsaviDB.Bench;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class ComplexJoinBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 50_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE customers(id INT PRIMARY KEY, name TEXT, region INT);");
        BenchHelper.Exec(_conn, "CREATE TABLE orders(id INT PRIMARY KEY, cust_id INT, amount REAL);");
        BenchHelper.Exec(_conn, "CREATE TABLE items(id INT PRIMARY KEY, order_id INT, price REAL, qty INT);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_orders_cust ON orders(cust_id);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_items_order ON items(order_id);");

        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            BenchHelper.Exec(_conn, $"INSERT INTO customers VALUES({i}, 'cust_{i}', {i % 5});");
            BenchHelper.Exec(_conn, $"INSERT INTO orders VALUES({i}, {i % (Rows / 2)}, {(i * 3.7) % 1000});");
            BenchHelper.Exec(_conn, $"INSERT INTO items VALUES({i}, {i % (Rows / 2)}, {(i * 2.3) % 500}, {(i % 10) + 1});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "3-table INNER JOINs")]
    public int ThreeTableJoin()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id, o.id, i.id FROM customers c
            INNER JOIN orders o ON c.id = o.cust_id
            INNER JOIN items i ON o.id = i.order_id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Mixed INNER + LEFT JOINs")]
    public int MixedJoinTypes()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.id, o.id, i.id FROM customers c
            LEFT JOIN orders o ON c.id = o.cust_id
            INNER JOIN items i ON o.id = i.order_id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "3-table JOIN with GROUP BY")]
    public int JoinWithGroupBy()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT c.region, COUNT(*), SUM(i.qty)
            FROM customers c
            INNER JOIN orders o ON c.id = o.cust_id
            INNER JOIN items i ON o.id = i.order_id
            GROUP BY c.region;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Composite key JOIN")]
    public int CompositeKeyJoin()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT o.id FROM orders o
            INNER JOIN items i ON (o.id = i.order_id AND o.cust_id = i.id);";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class SubqueryVariationsBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 50_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT);");
        BenchHelper.Exec(_conn, "CREATE TABLE t2(id INT PRIMARY KEY, ref_id INT, score REAL);");
        BenchHelper.Exec(_conn, "CREATE TABLE t3(id INT PRIMARY KEY, ref_id INT, data TEXT);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_t2_ref ON t2(ref_id);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_t3_ref ON t3(ref_id);");

        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            BenchHelper.Exec(_conn, $"INSERT INTO t1 VALUES({i}, {i * 7 % Rows});");
            BenchHelper.Exec(_conn, $"INSERT INTO t2 VALUES({i}, {i % (Rows / 3)}, {(i * 13.7) % 100.0});");
            BenchHelper.Exec(_conn, $"INSERT INTO t3 VALUES({i}, {i % (Rows / 2)}, 'data_{i}');");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "Nested subquery (2 levels)")]
    public int NestedSubquery()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT * FROM t1 WHERE id IN (
                SELECT ref_id FROM t2 WHERE score > (
                    SELECT AVG(score) FROM t2
                )
            );";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Correlated subquery")]
    public int CorrelatedSubquery()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT * FROM t1 WHERE id IN (
                SELECT ref_id FROM t2 WHERE t2.ref_id < t1.id AND t2.score > 50
            );";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Multiple EXISTS")]
    public int MultipleExists()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT * FROM t1 WHERE
            EXISTS (SELECT 1 FROM t2 WHERE t2.ref_id = t1.id) AND
            EXISTS (SELECT 1 FROM t3 WHERE t3.ref_id = t1.id);";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "UNION with ORDER BY")]
    public int UnionOrderBy()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id FROM t1 WHERE val > 1000
            UNION
            SELECT ref_id FROM t2 WHERE score > 50
            ORDER BY id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 2, targetCount: 3)]
public class BulkInsertBenchmark
{
    private const int Rows = 100_000;
    private SatsaviConnection _conn;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE bulk(id INT PRIMARY KEY, val INT, status TEXT);");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "Bulk INSERT (100K rows)")]
    public int BulkInsert()
    {
        // Clear table for each iteration
        BenchHelper.Exec(_conn, "DELETE FROM bulk;");
        
        BenchHelper.Exec(_conn, "BEGIN");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO bulk VALUES(?, ?, ?)";
        
        for (int i = 0; i < Rows; i++)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
            cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i * 7 % Rows });
            cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = (i % 3) == 0 ? "active" : "inactive" });
            cmd.ExecuteNonQuery();
        }
        BenchHelper.Exec(_conn, "COMMIT");
        
        return Rows;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 2, targetCount: 3)]
public class BulkUpdateDeleteBenchmarks
{
    private const int Rows = 100_000;
    private SatsaviConnection _conn;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE bulk(id INT PRIMARY KEY, val INT, status TEXT);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_status ON bulk(status);");
        
        // Populate table once for all iterations
        BenchHelper.Exec(_conn, "BEGIN");
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO bulk VALUES(?, ?, ?)";
        
        for (int i = 0; i < Rows; i++)
        {
            cmd.Parameters.Clear();
            cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
            cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i * 7 % Rows });
            cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = (i % 3) == 0 ? "active" : "inactive" });
            cmd.ExecuteNonQuery();
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "Bulk UPDATE with WHERE")]
    public int BulkUpdateWhere()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE bulk SET val = val + 100 WHERE status = 'active';";
        return cmd.ExecuteNonQuery();
    }

    [Benchmark(Description = "Bulk DELETE with WHERE")]
    public int BulkDeleteWhere()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM bulk WHERE status = 'inactive' AND id % 2 = 0;";
        return cmd.ExecuteNonQuery();
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class IndexUtilizationBenchmarks
{
    private SatsaviConnection _conn;
    private SatsaviConnection _connNoIndex;
    private const int Rows = 100_000;

    [GlobalSetup]
    public void Setup()
    {
        // Connection WITH indexes
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE data(id INT PRIMARY KEY, val INT, category TEXT, score REAL);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_val ON data(val);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_cat ON data(category);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            BenchHelper.Exec(_conn, $"INSERT INTO data VALUES({i}, {i * 7 % Rows}, '{cat}', {(i * 13.7) % 100.0});");
        }
        BenchHelper.Exec(_conn, "COMMIT");

        // Connection WITHOUT indexes
        _connNoIndex = BenchHelper.OpenMemory();
        BenchHelper.Exec(_connNoIndex, "CREATE TABLE data(id INT PRIMARY KEY, val INT, category TEXT, score REAL);");
        
        BenchHelper.Exec(_connNoIndex, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            BenchHelper.Exec(_connNoIndex, $"INSERT INTO data VALUES({i}, {i * 7 % Rows}, '{cat}', {(i * 13.7) % 100.0});");
        }
        BenchHelper.Exec(_connNoIndex, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _conn?.Dispose();
        _connNoIndex?.Dispose();
    }

    [Benchmark(Description = "Indexed column WHERE")]
    public int IndexedWhere()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM data WHERE val = 42;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Non-indexed column WHERE")]
    public int NonIndexedWhere()
    {
        int count = 0;
        using var cmd = _connNoIndex.CreateCommand();
        cmd.CommandText = "SELECT * FROM data WHERE val = 42;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Index covering query")]
    public int IndexCoveringQuery()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT val FROM data WHERE val > 1000;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class EdgeCaseBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 100_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE edge(id INT PRIMARY KEY, val INT, txt TEXT, data REAL);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            // Mix of NULLs and values
            var val = (i % 10) == 0 ? "NULL" : i.ToString();
            var txt = (i % 5) == 0 ? "NULL" : $"'text_{i}'";
            var data = (i % 7) == 0 ? "NULL" : ((i * 1.5) % 1000).ToString();
            
            BenchHelper.Exec(_conn, $"INSERT INTO edge VALUES({i}, {val}, {txt}, {data});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "WHERE matches nothing")]
    public int EmptyResultSet()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM edge WHERE id > 999999999;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "WHERE matches all rows")]
    public int FullTableScan()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM edge WHERE id >= 0;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "NULL-heavy aggregation")]
    public int AggregateWithNulls()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COUNT(val), SUM(val), AVG(data) FROM edge;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "DISTINCT with many NULLs")]
    public int DistinctWithNulls()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT val FROM edge;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class ComplexFilteringBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 100_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE filter_test(id INT PRIMARY KEY, a INT, b INT, c INT, d TEXT, e REAL);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_a ON filter_test(a);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            BenchHelper.Exec(_conn, $@"
                INSERT INTO filter_test VALUES({i}, {i % 100}, {i % 50}, {i % 25}, 'cat_{i % 10}', {(i * 0.7) % 100.0});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "Complex AND/OR WHERE")]
    public int ComplexAndOr()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT * FROM filter_test
            WHERE (a > 50 AND b < 30) OR (c = 10 AND a < 20) OR (e > 75 AND b > 40);";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "WHERE + GROUP BY + HAVING + ORDER BY")]
    public int CompletelyComplex()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT d, COUNT(*), SUM(a), AVG(e)
            FROM filter_test
            WHERE a > 30 AND b < 40
            GROUP BY d
            HAVING COUNT(*) > 100
            ORDER BY AVG(e) DESC
            LIMIT 20;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "DISTINCT + ORDER BY")]
    public int DistinctOrderBy()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = @"
            SELECT DISTINCT d FROM filter_test
            WHERE a > 20
            ORDER BY d;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class SortingScenariosBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 100_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE sort_data(id INT PRIMARY KEY, val INT, score REAL, category TEXT);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_category ON sort_data(category);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            BenchHelper.Exec(_conn, $"INSERT INTO sort_data VALUES({i}, {i * 7 % Rows}, {(i * 13.7) % 100.0}, '{cat}');");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "Sort full result set")]
    public int SortFullSet()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sort_data ORDER BY score;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Sort with LIMIT")]
    public int SortWithLimit()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sort_data ORDER BY score LIMIT 100;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Filter then sort")]
    public int FilterThenSort()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sort_data WHERE category = 'A' ORDER BY score DESC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "Multi-column sort")]
    public int MultiColumnSort()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM sort_data ORDER BY category ASC, score DESC, val ASC;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}
