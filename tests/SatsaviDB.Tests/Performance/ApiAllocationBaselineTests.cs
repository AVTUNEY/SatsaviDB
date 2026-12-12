using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ApiAllocationBaselineTests
{
    [Fact]
    public void PublicApi_AllocationBaselinesRemainBounded()
    {
        var observed = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["connection_open_close"] = MeasureConnectionOpenClose(),
            ["command_create_dispose"] = MeasureCommandCreateDispose(),
            ["typed_parameter_updates"] = MeasureTypedParameterUpdates(),
            ["prepared_non_query"] = MeasurePreparedNonQuery(),
            ["prepared_scalar"] = MeasurePreparedScalar(),
            ["alternating_wal_autocommit"] = MeasureAlternatingWalAutocommit(),
            ["reader_typed_getters"] = MeasureReaderTypedGetters(),
            ["reader_blob_span"] = MeasureReaderBlobSpan(),
            ["transaction_rollback"] = MeasureTransactionRollback(),
            ["health_snapshot"] = MeasureHealthSnapshot(),
            ["memory_vfs_read"] = MeasureMemoryVfsRead(),
        };

        var limits = new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["connection_open_close"] = 60_000,
            ["command_create_dispose"] = 112,
            ["typed_parameter_updates"] = 0,
            ["prepared_non_query"] = 300,
            ["prepared_scalar"] = 24,
            ["alternating_wal_autocommit"] = 900,
            ["reader_typed_getters"] = 0,
            ["reader_blob_span"] = 0,
            ["transaction_rollback"] = 400,
            ["health_snapshot"] = 0,
            ["memory_vfs_read"] = 0,
        };

        string[] failures = observed
            .Where(pair => pair.Value > limits[pair.Key])
            .Select(pair => $"{pair.Key}: observed {pair.Value} B/op, limit {limits[pair.Key]} B/op")
            .ToArray();
        Assert.True(failures.Length == 0, string.Join(Environment.NewLine, failures));
    }

    private static long MeasureConnectionOpenClose()
        => MeasureMedian(() =>
        {
            using var connection = new SatsaviConnection(":memory:");
            connection.Open();
        }, iterations: 20);

    private static long MeasureCommandCreateDispose()
    {
        using var connection = OpenConnection();
        return MeasureMedian(() => connection.CreateCommand().Dispose(), iterations: 1_000);
    }

    private static long MeasureTypedParameterUpdates()
    {
        var integer = new SatsaviParameter("?1", null);
        var real = new SatsaviParameter("?2", null);
        var text = new SatsaviParameter("?3", null);
        var blob = new SatsaviParameter("?4", null);
        byte[] payload = [1, 2, 3, 4];
        return MeasureMedian(() =>
        {
            integer.SetInt64(42);
            real.SetDouble(2.5);
            text.SetText("stable");
            blob.SetBlob(payload);
        }, iterations: 10_000);
    }

    private static long MeasurePreparedNonQuery()
    {
        using var connection = OpenConnection();
        connection.ExecuteNonQuery("CREATE TABLE api_write(id INTEGER PRIMARY KEY, value INTEGER)");
        connection.ExecuteNonQuery("INSERT INTO api_write VALUES (1, 0)");
        using var command = connection.CreateCommand(
            "UPDATE api_write SET value = ?1 WHERE id = 1");
        SatsaviParameter value = command.Parameters.AddWithValue("?1", 0L);
        command.Prepare();
        long sequence = 0;
        return MeasureMedian(() =>
        {
            value.SetInt64(++sequence);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Prepared update changed an unexpected row count.");
        }, iterations: 100);
    }

    private static long MeasureAlternatingWalAutocommit()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string path = Path.Combine(directory, "alternating.satsavi");
            using SatsaviConnection first = OpenWalNormal(path);
            using SatsaviConnection second = OpenWalNormal(path);
            first.ExecuteNonQuery("CREATE TABLE api_alternating(id INTEGER PRIMARY KEY, writer INTEGER)");
            _ = second.ExecuteScalar("SELECT count(*) FROM api_alternating");
            using SatsaviCommand insertFirst = first.CreateCommand(
                "INSERT INTO api_alternating(id, writer) VALUES (?1, 1)");
            using SatsaviCommand insertSecond = second.CreateCommand(
                "INSERT INTO api_alternating(id, writer) VALUES (?1, 2)");
            SatsaviParameter firstId = insertFirst.Parameters.AddWithValue("?1", 0L);
            SatsaviParameter secondId = insertSecond.Parameters.AddWithValue("?1", 0L);
            insertFirst.Prepare();
            insertSecond.Prepare();
            long sequence = 0;
            return MeasureMedian(() =>
            {
                firstId.SetInt64(++sequence);
                secondId.SetInt64(++sequence);
                if (insertFirst.ExecuteNonQuery() + insertSecond.ExecuteNonQuery() != 2)
                    throw new InvalidOperationException("Alternating inserts changed an unexpected row count.");
            }, iterations: 50) / 2;
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static SatsaviConnection OpenWalNormal(string path)
    {
        var connection = new SatsaviConnection(path);
        connection.Open();
        _ = connection.ExecuteScalar("PRAGMA journal_mode=WAL");
        connection.ExecuteNonQuery("PRAGMA synchronous=NORMAL");
        return connection;
    }

    private static long MeasurePreparedScalar()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand("SELECT ?1 + 1");
        SatsaviParameter value = command.Parameters.AddWithValue("?1", 0L);
        command.Prepare();
        long sequence = 0;
        return MeasureMedian(() =>
        {
            value.SetInt64(++sequence);
            _ = command.ExecuteScalar();
        }, iterations: 1_000);
    }

    private static long MeasureReaderTypedGetters()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand("SELECT 42, 2.5, 'stable'");
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("Allocation baseline reader returned no row.");
        _ = reader.GetString(2);
        return MeasureMedian(() =>
        {
            _ = reader.GetInt64(0);
            _ = reader.GetDouble(1);
            _ = reader.GetString(2);
        }, iterations: 10_000);
    }

    private static long MeasureReaderBlobSpan()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand("SELECT x'0102030405060708'");
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            throw new InvalidOperationException("Allocation baseline blob reader returned no row.");
        byte[] destination = new byte[8];
        return MeasureMedian(() =>
        {
            if (reader.GetBytes(0, destination) != destination.Length)
                throw new InvalidOperationException("Blob span read returned an unexpected length.");
        }, iterations: 10_000);
    }

    private static long MeasureTransactionRollback()
    {
        using var connection = OpenConnection();
        return MeasureMedian(() =>
        {
            using SatsaviTransaction transaction = connection.BeginTransaction();
            transaction.Rollback();
        }, iterations: 100);
    }

    private static long MeasureHealthSnapshot()
    {
        using var connection = OpenConnection();
        return MeasureMedian(() => _ = connection.GetHealthSnapshot(), iterations: 10_000);
    }

    private static long MeasureMemoryVfsRead()
    {
        MemoryVfs vfs = MemoryVfs.Instance;
        string path = $"api-allocation-{Guid.NewGuid():N}";
        ResultCode openResult = vfs.Open(path,
            OpenFlags.ReadWrite | OpenFlags.Create, out IVirtualFile? file, out _);
        if (openResult != ResultCode.OK || file is null)
            throw new InvalidOperationException($"Memory VFS open failed: {openResult}.");
        using (file)
        {
            byte[] source = new byte[64];
            byte[] destination = new byte[64];
            if (file.Write(source, source.Length, 0) != ResultCode.OK)
                throw new InvalidOperationException("Memory VFS setup write failed.");
            long allocated = MeasureMedian(() =>
            {
                ResultCode result = file.Read(destination, destination.Length, 0);
                if (result != ResultCode.OK)
                    throw new InvalidOperationException($"Memory VFS read failed: {result}.");
            }, iterations: 10_000);
            _ = vfs.Delete(path, syncDir: false);
            return allocated;
        }
    }

    private static SatsaviConnection OpenConnection()
    {
        var connection = new SatsaviConnection(":memory:");
        connection.Open();
        return connection;
    }

    private static long MeasureMedian(Action action, int iterations)
    {
        for (int i = 0; i < Math.Min(iterations, 32); i++)
            action();

        var samples = new long[5];
        for (int sample = 0; sample < samples.Length; sample++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
                action();
            samples[sample] =
                (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
        }

        Array.Sort(samples);
        return samples[samples.Length / 2];
    }
}
