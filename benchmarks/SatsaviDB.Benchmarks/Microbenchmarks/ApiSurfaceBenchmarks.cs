using BenchmarkDotNet.Attributes;
using SatsaviDB;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
public class ApiSurfaceBenchmarks
{
    private SatsaviConnection _connection = null!;
    private SatsaviCommand _scalar = null!;
    private SatsaviParameter _scalarParameter = null!;
    private SatsaviCommand _update = null!;
    private SatsaviParameter _updateParameter = null!;
    private SatsaviCommand _readerCommand = null!;
    private SatsaviCommand _blobReaderCommand = null!;
    private SatsaviConnection _readerConnection = null!;
    private SatsaviConnection _blobConnection = null!;
    private SatsaviParameter _integer = null!;
    private SatsaviParameter _real = null!;
    private SatsaviParameter _text = null!;
    private SatsaviParameter _blob = null!;
    private SatsaviDataReader _reader = null!;
    private SatsaviDataReader _blobReader = null!;
    private readonly byte[] _payload = [1, 2, 3, 4, 5, 6, 7, 8];
    private readonly byte[] _destination = new byte[8];
    private long _sequence;

    [GlobalSetup]
    public void Setup()
    {
        _connection = new SatsaviConnection(":memory:");
        _connection.Open();
        _connection.ExecuteNonQuery("DROP TABLE IF EXISTS api_benchmark");
        _connection.ExecuteNonQuery(
            "CREATE TABLE api_benchmark(id INTEGER PRIMARY KEY, value INTEGER)");
        _connection.ExecuteNonQuery("INSERT INTO api_benchmark VALUES (1, 0)");

        _scalar = _connection.CreateCommand("SELECT ?1 + 1");
        _scalarParameter = _scalar.Parameters.AddWithValue("?1", 0L);
        _scalar.Prepare();

        _update = _connection.CreateCommand(
            "UPDATE api_benchmark SET value = ?1 WHERE id = 1");
        _updateParameter = _update.Parameters.AddWithValue("?1", 0L);
        _update.Prepare();

        _integer = new SatsaviParameter("?1", null);
        _real = new SatsaviParameter("?2", null);
        _text = new SatsaviParameter("?3", null);
        _blob = new SatsaviParameter("?4", null);

        _readerConnection = new SatsaviConnection(":memory:");
        _readerConnection.Open();
        _readerCommand = _readerConnection.CreateCommand("SELECT 42, 2.5, 'stable'");
        _reader = _readerCommand.ExecuteReader();
        _reader.Read();
        _ = _reader.GetString(2);

        _blobConnection = new SatsaviConnection(":memory:");
        _blobConnection.Open();
        _blobReaderCommand = _blobConnection.CreateCommand("SELECT x'0102030405060708'");
        _blobReader = _blobReaderCommand.ExecuteReader();
        _blobReader.Read();
    }

    [Benchmark]
    public void RentAndReturnCommand()
        => _connection.CreateCommand().Dispose();

    [Benchmark]
    public void UpdateTypedParameters()
    {
        _integer.SetInt64(42);
        _real.SetDouble(2.5);
        _text.SetText("stable");
        _blob.SetBlob(_payload);
    }

    [Benchmark]
    public object? ExecutePreparedScalar()
    {
        _scalarParameter.SetInt64(++_sequence);
        return _scalar.ExecuteScalar();
    }

    [Benchmark]
    public int ExecutePreparedNonQuery()
    {
        _updateParameter.SetInt64(++_sequence);
        return _update.ExecuteNonQuery();
    }

    [Benchmark]
    public long ReadTypedValues()
        => _reader.GetInt64(0) + (long)_reader.GetDouble(1) +
           (_reader.GetString(2)?.Length ?? 0);

    [Benchmark]
    public int ReadBlobIntoCallerBuffer()
        => _blobReader.GetBytes(0, _destination);

    [Benchmark]
    public void BeginAndRollbackTransaction()
    {
        using SatsaviTransaction transaction = _connection.BeginTransaction();
        transaction.Rollback();
    }

    [Benchmark]
    public SatsaviDatabaseHealth GetHealthSnapshot()
        => _connection.GetHealthSnapshot();

    [GlobalCleanup]
    public void Cleanup()
    {
        _reader.Dispose();
        _blobReader.Dispose();
        _readerCommand.Dispose();
        _blobReaderCommand.Dispose();
        _readerConnection.Dispose();
        _blobConnection.Dispose();
        _scalar.Dispose();
        _update.Dispose();
        _connection.Dispose();
    }
}
