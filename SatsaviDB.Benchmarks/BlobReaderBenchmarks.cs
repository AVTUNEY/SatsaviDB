using BenchmarkDotNet.Attributes;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class BlobReaderBenchmarks
{
    private SatsaviConnection _connection = null!;
    private SatsaviCommand _command = null!;
    private byte[] _destination = null!;

    [Params(1, 128)]
    public int RowCount { get; set; }

    [Params(64, 16_384)]
    public int PayloadSize { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _connection = new SatsaviConnection(":memory:");
        _connection.Open();

        using (var create = _connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE payloads(id INTEGER PRIMARY KEY, payload BLOB)";
            create.ExecuteNonQuery();
        }

        byte[] payload = new byte[PayloadSize];
        using (var insert = _connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO payloads VALUES (?1, ?2)";
            var id = insert.Parameters.AddWithValue("?1", 0);
            insert.Parameters.AddWithValue("?2", payload);
            insert.Prepare();
            for (int i = 0; i < RowCount; i++)
            {
                id.Value = i;
                payload[0] = (byte)i;
                insert.ExecuteNonQuery();
            }
        }

        _command = _connection.CreateCommand();
        _command.CommandText = "SELECT payload FROM payloads ORDER BY id";
        _command.Prepare();
        _destination = new byte[PayloadSize];
    }

    [Benchmark(Baseline = true)]
    public long MaterializeBlobArrays()
    {
        long checksum = 0;
        using var reader = _command.ExecuteReader();
        while (reader.Read())
        {
            byte[] value = reader.GetBlob(0)!;
            checksum += value[0] + value[^1];
        }
        return checksum;
    }

    [Benchmark]
    public long CopyIntoCallerBuffer()
    {
        long checksum = 0;
        using var reader = _command.ExecuteReader();
        while (reader.Read())
        {
            int copied = reader.GetBytes(0, _destination);
            checksum += _destination[0] + _destination[copied - 1];
        }
        return checksum;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _command.Dispose();
        _connection.Dispose();
    }
}
