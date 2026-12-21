using Xunit;

namespace SatsaviDB.Tests;

public sealed class VacuumConcurrencyTests : IDisposable
{
    private const int Writers = 3;
    private const int RowsPerWriter = 60;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");

    public VacuumConcurrencyTests() => Directory.CreateDirectory(_directory);

    private string DatabasePath => Path.Combine(_directory, "shared.satsavi");

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_directory);

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public async Task VacuumBesideWritersAndReaders_LosesNoRow(string journalMode)
    {
        using var observer = Open();
        DbHelper.Exec(observer, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(observer, "CREATE TABLE filler(a INTEGER PRIMARY KEY, b TEXT)");
        for (int writer = 0; writer < Writers; writer++)
            DbHelper.Exec(observer, $"CREATE TABLE t{writer}(a INTEGER PRIMARY KEY, b TEXT UNIQUE)");
        using var stop = new CancellationTokenSource();

        Task[] writers = Enumerable.Range(0, Writers).Select(writer => Task.Run(() => Write(writer))).ToArray();
        Task reader = Task.Run(() => Read(stop.Token));
        Task vacuum = Task.Run(() => Vacuum(stop.Token));
        Task opener = Task.Run(() => OpenRepeatedly(stop.Token));
        try
        {
            await Task.WhenAll(writers);
        }
        finally
        {
            stop.Cancel();
        }
        await Task.WhenAll(reader, vacuum, opener);

        for (int writer = 0; writer < Writers; writer++)
        {
            Assert.Equal($"{RowsPerWriter} {RowsPerWriter}",
                DbHelper.Scalar(observer, $"SELECT count(*) || ' ' || count(DISTINCT b) FROM t{writer}"));
        }
        Assert.Equal("ok", DbHelper.Scalar(observer, "PRAGMA integrity_check"));
        DbHelper.Exec(observer, "VACUUM");
        observer.Checkpoint(SatsaviCheckpointMode.Truncate);
        Assert.Equal(long.Parse(DbHelper.Scalar(observer, "PRAGMA page_count")!) * 4096,
            new FileInfo(DatabasePath).Length);
        Assert.Equal("ok", DbHelper.Scalar(observer, "PRAGMA integrity_check"));
    }

    private void Write(int writer)
    {
        using var connection = Open();
        for (int row = 0; row < RowsPerWriter; row++)
        {
            DbHelper.Exec(connection, $"INSERT INTO t{writer}(b) VALUES (printf('%0*d', {100 + row % 7 * 900}, {row}))");
            if (row % 5 == 0)
                DbHelper.Exec(connection, $"INSERT INTO filler(b) SELECT zeroblob(3000) FROM ({VacuumCompactionTests.Numbers(20)})");
            if (row % 5 == 3)
                DbHelper.Exec(connection, "DELETE FROM filler");
        }
    }

    private void Read(CancellationToken stop)
    {
        using var connection = Open();
        while (!stop.IsCancellationRequested)
        {
            DbHelper.Exec(connection, "BEGIN");
            string? first = DbHelper.Scalar(connection, "SELECT count(*) || ' ' || coalesce(sum(length(b)), 0) FROM t0");
            string? second = DbHelper.Scalar(connection, "SELECT count(*) || ' ' || coalesce(sum(length(b)), 0) FROM t0");
            DbHelper.Exec(connection, "COMMIT");
            Assert.Equal(first, second);
        }
    }

    private void OpenRepeatedly(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            using var connection = Open();
            Assert.Equal("1", DbHelper.Scalar(connection,
                "SELECT (SELECT count(*) FROM t1) = (SELECT count(*) FROM t1 WHERE b >= '0')"));
        }
    }

    private void Vacuum(CancellationToken stop)
    {
        using var connection = Open();
        while (!stop.IsCancellationRequested)
        {
            DbHelper.Exec(connection, "VACUUM");
            connection.Checkpoint(SatsaviCheckpointMode.Passive);
        }
    }

    private SatsaviConnection Open()
    {
        var connection = new SatsaviConnection(DatabasePath) { BusyTimeout = 30_000 };
        connection.Open();
        return connection;
    }
}
