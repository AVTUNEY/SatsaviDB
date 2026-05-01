using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Diagnosers;
using SatsaviDB;
using System;
using System.Collections.Generic;

namespace SatsaviDB.Bench;

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class SelectBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 100_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT, cat TEXT, score REAL);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_val ON t(val);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_cat ON t(cat);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            BenchHelper.Exec(_conn, $"INSERT INTO t VALUES({i}, {i * 7 % Rows}, '{cat}', {(i * 13.7) % 100.0});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "SELECT COUNT(*)")]
    public object SelectCount()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM t;";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return reader[0];
    }

    [Benchmark(Description = "SELECT * WHERE val = 42")]
    public int SelectWhere()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM t WHERE val = 42;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "SELECT DISTINCT cat")]
    public int SelectDistinct()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT cat FROM t;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "SELECT * ORDER BY score")]
    public int SelectOrderBy()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM t ORDER BY score;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "SELECT * LIMIT 100 OFFSET 1000")]
    public int SelectLimitOffset()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM t LIMIT 100 OFFSET 1000;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class GroupByBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 100_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT, cat TEXT, score REAL);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_cat ON t(cat);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            BenchHelper.Exec(_conn, $"INSERT INTO t VALUES({i}, {i * 7 % Rows}, '{cat}', {(i * 13.7) % 100.0});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "GROUP BY single column")]
    public int GroupBySimple()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT cat, COUNT(*) FROM t GROUP BY cat;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "GROUP BY with SUM")]
    public int GroupBySumAggregate()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT cat, SUM(val) FROM t GROUP BY cat;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "GROUP BY with multiple aggregates")]
    public int GroupByMultipleAggregates()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT cat, COUNT(*), SUM(val), AVG(score), MIN(val), MAX(val) FROM t GROUP BY cat;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "GROUP BY with HAVING")]
    public int GroupByHaving()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT cat, COUNT(*) FROM t GROUP BY cat HAVING COUNT(*) > 5000;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class JoinBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 50_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT, name TEXT);");
        BenchHelper.Exec(_conn, "CREATE TABLE t2(id INT PRIMARY KEY, ref_id INT, score REAL);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_t2_ref ON t2(ref_id);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            BenchHelper.Exec(_conn, $"INSERT INTO t1 VALUES({i}, {i * 7 % Rows}, 'name_{i}');");
            BenchHelper.Exec(_conn, $"INSERT INTO t2 VALUES({i}, {i % (Rows / 2)}, {(i * 13.7) % 100.0});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "INNER JOIN")]
    public int InnerJoin()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT t1.id, t2.id, t1.val FROM t1 INNER JOIN t2 ON t1.id = t2.ref_id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "LEFT JOIN")]
    public int LeftJoin()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT t1.id, t2.id FROM t1 LEFT JOIN t2 ON t1.id = t2.ref_id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "SELF JOIN")]
    public int SelfJoin()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT a.id, b.id FROM t1 a, t1 b WHERE a.val = b.val LIMIT 10000;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "JOIN with GROUP BY")]
    public int JoinWithGroupBy()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT t1.id, COUNT(*) FROM t1 INNER JOIN t2 ON t1.id = t2.ref_id GROUP BY t1.id;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class SubqueryBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 50_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT);");
        BenchHelper.Exec(_conn, "CREATE TABLE t2(id INT PRIMARY KEY, ref_id INT, score REAL);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_t2_ref ON t2(ref_id);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            BenchHelper.Exec(_conn, $"INSERT INTO t1 VALUES({i}, {i * 7 % Rows});");
            BenchHelper.Exec(_conn, $"INSERT INTO t2 VALUES({i}, {i % (Rows / 2)}, {(i * 13.7) % 100.0});");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "IN subquery")]
    public int InSubquery()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM t1 WHERE id IN (SELECT ref_id FROM t2);";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "EXISTS subquery (CRITICAL!)")]
    public int ExistsSubquery()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM t1 WHERE EXISTS (SELECT 1 FROM t2 WHERE t2.ref_id = t1.id);";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }

    [Benchmark(Description = "UNION subquery")]
    public int UnionSubquery()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM t1 WHERE val > 1000 UNION SELECT ref_id FROM t2 WHERE score > 50;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 3, targetCount: 5)]
public class UpdateDeleteBenchmarks
{
    private SatsaviConnection _conn;
    private const int Rows = 50_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT, status TEXT);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_status ON t(status);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < Rows; i++)
        {
            var status = (i % 3) == 0 ? "active" : "inactive";
            BenchHelper.Exec(_conn, $"INSERT INTO t VALUES({i}, {i * 7 % Rows}, '{status}');");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "UPDATE WHERE indexed column")]
    public int UpdateWhere()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "UPDATE t SET val = val + 1 WHERE status = 'active';";
        return cmd.ExecuteNonQuery();
    }

    [Benchmark(Description = "DELETE WHERE indexed column")]
    public int DeleteWhere()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM t WHERE status = 'inactive';";
        return cmd.ExecuteNonQuery();
    }
}

[MemoryDiagnoser]
[SimpleJob(warmupCount: 2, targetCount: 3)]
public class LargeDataBenchmarks
{
    private SatsaviConnection _conn;
    private const int LargeRows = 500_000;

    [GlobalSetup]
    public void Setup()
    {
        _conn = BenchHelper.OpenMemory();
        BenchHelper.Exec(_conn, "CREATE TABLE big(id INT PRIMARY KEY, val INT, cat TEXT);");
        BenchHelper.Exec(_conn, "CREATE INDEX ix_val ON big(val);");
        
        BenchHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < LargeRows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            BenchHelper.Exec(_conn, $"INSERT INTO big VALUES({i}, {i * 7 % LargeRows}, '{cat}');");
        }
        BenchHelper.Exec(_conn, "COMMIT");
    }

    [GlobalCleanup]
    public void Cleanup() => _conn?.Dispose();

    [Benchmark(Description = "SELECT COUNT(*) on 500K rows")]
    public object SelectCountLarge()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM big;";
        using var reader = cmd.ExecuteReader();
        reader.Read();
        return reader[0];
    }

    [Benchmark(Description = "GROUP BY on 500K rows")]
    public int GroupByLarge()
    {
        int count = 0;
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT cat, COUNT(*), SUM(val) FROM big GROUP BY cat;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) count++;
        return count;
    }
}
