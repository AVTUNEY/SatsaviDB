using BenchmarkDotNet.Attributes;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
public class UnboundedSorterBenchmarks
{
    private SatsaviConnection _connection = null!;
    private SatsaviCommand _command = null!;

    [Params(1_000, 100_000)]
    public int RowCount { get; set; }

    [Params(false, true)]
    public bool WideRows { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _connection = new SatsaviConnection(":memory:");
        _connection.Open();
        _connection.ExecuteNonQuery("CREATE TABLE sort_input(id INTEGER PRIMARY KEY, sort_key TEXT, payload TEXT)");
        _connection.ExecuteNonQuery("BEGIN");
        using (var insert = _connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO sort_input VALUES (?1, ?2, ?3)";
            insert.Prepare();
            string payload = new('x', WideRows ? 512 : 8);
            for (int i = 0; i < RowCount; i++)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("?1", i);
                insert.Parameters.AddWithValue("?2", $"key-{(RowCount - i) % 997:D4}-{i:D8}");
                insert.Parameters.AddWithValue("?3", payload);
                insert.ExecuteNonQuery();
            }
        }
        _connection.ExecuteNonQuery("COMMIT");

        _command = _connection.CreateCommand();
        _command.CommandText = "SELECT id, sort_key, payload FROM sort_input ORDER BY sort_key, id";
        _command.Prepare();
    }

    [Benchmark]
    public long SortAndConsume()
    {
        long checksum = 0;
        using var reader = _command.ExecuteReader();
        while (reader.Read())
            checksum += reader.GetInt64(0);
        return checksum;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _command.Dispose();
        _connection.Dispose();
    }
}

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class ComplexPatternBenchmarks
{
    private SatsaviConnection _connection = null!;
    private SatsaviCommand _like = null!;
    private SatsaviCommand _glob = null!;

    [Params(1_000, 100_000)]
    public int RowCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _connection = new SatsaviConnection(":memory:");
        _connection.Open();
        _connection.ExecuteNonQuery("CREATE TABLE pattern_input(id INTEGER PRIMARY KEY, value TEXT)");
        _connection.ExecuteNonQuery("BEGIN");
        using (var insert = _connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO pattern_input VALUES (?1, ?2)";
            insert.Prepare();
            for (int i = 0; i < RowCount; i++)
            {
                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("?1", i);
                insert.Parameters.AddWithValue("?2", $"prefix-{i:D8}-MIXED-suffix-{i % 31:D2}");
                insert.ExecuteNonQuery();
            }
        }
        _connection.ExecuteNonQuery("COMMIT");

        _like = _connection.CreateCommand();
        _like.CommandText = "SELECT COUNT(*) FROM pattern_input WHERE value LIKE '%fix-12%MIX_D%suffix%'";
        _like.Prepare();
        _glob = _connection.CreateCommand();
        _glob.CommandText = "SELECT COUNT(*) FROM pattern_input WHERE value GLOB '*fix-12*MIX?D*suffix*'";
        _glob.Prepare();
    }

    [Benchmark]
    public object? Like() => _like.ExecuteScalar();

    [Benchmark]
    public object? Glob() => _glob.ExecuteScalar();

    [GlobalCleanup]
    public void Cleanup()
    {
        _like.Dispose();
        _glob.Dispose();
        _connection.Dispose();
    }
}
