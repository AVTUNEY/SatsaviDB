using Xunit;

namespace SatsaviDB.Tests;

public sealed class WriterStatementFormConcurrencyTests : IDisposable
{
    private const int Writers = 4;
    private const int IterationsPerWriter = 40;
    private readonly string _directory;
    private readonly string _path;

    public WriterStatementFormConcurrencyTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_WriterForms_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "forms.satsavi");
        using SatsaviConnection setup = Open();
        setup.ExecuteNonQuery("CREATE TABLE counter(id INTEGER PRIMARY KEY, n INTEGER NOT NULL)");
        setup.ExecuteNonQuery("INSERT INTO counter VALUES (1, 0)");
        setup.ExecuteNonQuery("CREATE TABLE log(id INTEGER PRIMARY KEY, writer INTEGER, seq INTEGER)");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_directory);

    public static TheoryData<string> IncrementForms => new()
    {
        "UPDATE counter SET n = n + 1 WHERE id = 1",
        "  \n\tUPDATE counter SET n = n + 1 WHERE id = 1",
        "-- leading comment\nUPDATE counter SET n = n + 1 WHERE id = 1",
        "\u002F* leading comment */ UPDATE counter SET n = n + 1 WHERE id = 1",
        "update counter set n = n + 1 where id = 1",
        "REPLACE INTO counter(id, n) SELECT 1, n + 1 FROM counter WHERE id = 1",
        "INSERT OR REPLACE INTO counter(id, n) SELECT 1, n + 1 FROM counter WHERE id = 1",
        "WITH cur AS (SELECT n FROM counter WHERE id = 1) UPDATE counter SET n = (SELECT n FROM cur) + 1 WHERE id = 1",
        "\u002F* c */ WITH cur AS (SELECT n FROM counter WHERE id = 1) UPDATE counter SET n = (SELECT n FROM cur) + 1 WHERE id = 1",
    };

    [Theory]
    [MemberData(nameof(IncrementForms))]
    public void ReadModifyWriteForms_AreSerializedAcrossConnections(string sql)
    {
        RunWriters((connection, _, _) => ExecuteNonQuery(connection, sql));

        using SatsaviConnection verify = Open();
        Assert.Equal((long)(Writers * IterationsPerWriter),
            verify.ExecuteScalar("SELECT n FROM counter WHERE id = 1"));
        Assert.Equal("ok", verify.ExecuteScalar("PRAGMA integrity_check"));
    }

    public static TheoryData<string> InsertForms => new()
    {
        "INSERT INTO log(id, writer, seq) VALUES (@w * 1000 + @s + 1, @w, @s)",
        "\u002F* c */ INSERT INTO log(id, writer, seq) VALUES (@w * 1000 + @s + 1, @w, @s)",
        "WITH one(k) AS (SELECT 1) INSERT INTO log(id, writer, seq) SELECT @w * 1000 + @s + k, @w, @s FROM one",
        "REPLACE INTO log(id, writer, seq) VALUES (@w * 1000 + @s + 1, @w, @s)",
        "INSERT OR IGNORE INTO log(id, writer, seq) VALUES (@w * 1000 + @s + 1, @w, @s)",
    };

    [Theory]
    [MemberData(nameof(InsertForms))]
    public void InsertForms_AreSerializedAndVisibleToOtherConnections(string sql)
    {
        using SatsaviConnection observer = Open();
        Assert.Equal(0L, observer.ExecuteScalar("SELECT count(*) FROM log"));

        RunWriters((connection, writer, seq) =>
        {
            using SatsaviCommand command = connection.CreateCommand(sql);
            command.Parameters.AddWithValue("@w", writer);
            command.Parameters.AddWithValue("@s", seq);
            Assert.Equal(1, command.ExecuteNonQuery());
        });

        Assert.Equal((long)(Writers * IterationsPerWriter), observer.ExecuteScalar("SELECT count(*) FROM log"));
        Assert.Equal((long)Writers, observer.ExecuteScalar("SELECT count(DISTINCT writer) FROM log"));
        Assert.Equal("ok", observer.ExecuteScalar("PRAGMA integrity_check"));
    }

    [Theory]
    [MemberData(nameof(IncrementForms))]
    public void WriteForms_InvalidateTheWritingConnectionsCaches(string sql)
    {
        using SatsaviConnection connection = Open();
        Assert.Equal(0L, connection.ExecuteScalar("SELECT n FROM counter WHERE id = 1"));
        ExecuteNonQuery(connection, sql);
        Assert.Equal(1L, connection.ExecuteScalar("SELECT n FROM counter WHERE id = 1"));
        using SatsaviConnection other = Open();
        Assert.Equal(1L, other.ExecuteScalar("SELECT n FROM counter WHERE id = 1"));
    }

    private void RunWriters(Action<SatsaviConnection, int, int> write)
    {
        var connections = new SatsaviConnection[Writers];
        try
        {
            for (int writer = 0; writer < Writers; writer++)
                connections[writer] = Open();
            using var start = new Barrier(Writers);
            var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
            var threads = new Thread[Writers];
            for (int writer = 0; writer < Writers; writer++)
            {
                int id = writer;
                threads[writer] = new Thread(() =>
                {
                    try
                    {
                        start.SignalAndWait();
                        for (int seq = 0; seq < IterationsPerWriter; seq++)
                            write(connections[id], id, seq);
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue(ex);
                    }
                });
                threads[writer].Start();
            }
            foreach (Thread thread in threads)
                Assert.True(thread.Join(TimeSpan.FromSeconds(60)));
            Assert.Empty(failures);
        }
        finally
        {
            foreach (SatsaviConnection? connection in connections)
                connection?.Dispose();
        }
    }

    private static void ExecuteNonQuery(SatsaviConnection connection, string sql)
    {
        using SatsaviCommand command = connection.CreateCommand(sql);
        command.ExecuteNonQuery();
    }

    private SatsaviConnection Open()
    {
        var connection = new SatsaviConnection(_path) { BusyTimeout = 30_000 };
        connection.Open();
        return connection;
    }
}
