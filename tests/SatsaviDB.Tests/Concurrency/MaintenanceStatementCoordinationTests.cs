using Xunit;

namespace SatsaviDB.Tests;

public sealed class MaintenanceStatementCoordinationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
    private string DatabasePath => Path.Combine(_directory, "shared.satsavi");

    public MaintenanceStatementCoordinationTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_directory);

    public static TheoryData<string, string> Cases()
    {
        var cases = new TheoryData<string, string>();
        foreach (string mode in new[] { "wal", "delete" })
        {
            foreach (string statement in new[]
            {
                "ANALYZE", "REINDEX", "VACUUM", "PRAGMA optimize", "PRAGMA user_version = 5", "PRAGMA application_id = 5",
                "/* note */ ANALYZE",
            })
                cases.Add(mode, statement);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Statement_KeepsATableThatAnotherConnectionJustCreated(string journalMode, string statement)
    {
        using var first = OpenWithTable(journalMode);
        using var second = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(second, "CREATE TABLE u(a)");
        DbHelper.Exec(second, "INSERT INTO u VALUES (1), (2), (3)");

        DbHelper.Exec(first, statement);

        Assert.Equal("3", DbHelper.Scalar(second, "SELECT count(*) FROM u"));
        Assert.Equal("3", DbHelper.Scalar(first, "SELECT count(*) FROM u"));
        Assert.Equal("ok", DbHelper.Scalar(first, "PRAGMA integrity_check"));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Statement_WaitsForAnotherConnectionThatIsWriting(string journalMode, string statement)
    {
        using var first = OpenWithTable(journalMode);
        using var second = DbHelper.OpenFile(DatabasePath);
        first.BusyTimeout = 50;
        DbHelper.Exec(second, "BEGIN");
        DbHelper.Exec(second, "CREATE TABLE u(a)");
        DbHelper.Exec(second, "INSERT INTO u VALUES (1), (2), (3)");

        Assert.Equal((int)ResultCode.Busy,
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(first, statement)).SatsaviErrorCode);
        DbHelper.Exec(second, "COMMIT");
        DbHelper.Exec(first, statement);

        Assert.Equal("3", DbHelper.Scalar(first, "SELECT count(*) FROM u"));
        Assert.Equal("ok", DbHelper.Scalar(second, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("wal")]
    [InlineData("delete")]
    public void HeaderValues_FollowTheTransactionAndReachOtherConnections(string journalMode)
    {
        using var first = OpenWithTable(journalMode);
        using var second = DbHelper.OpenFile(DatabasePath);
        foreach (string name in new[] { "user_version", "application_id" })
        {
            DbHelper.Exec(first, $"PRAGMA {name} = 5");
            Assert.Equal("5", DbHelper.Scalar(second, $"PRAGMA {name}"));
            DbHelper.Exec(first, "BEGIN");
            DbHelper.Exec(first, $"PRAGMA {name} = 8");
            Assert.Equal("8", DbHelper.Scalar(first, $"PRAGMA {name}"));
            DbHelper.Exec(first, "ROLLBACK");
            Assert.Equal("5", DbHelper.Scalar(first, $"PRAGMA {name}"));
            DbHelper.Exec(second, $"PRAGMA {name} = -3");
            Assert.Equal(DbHelper.Scalar(second, $"PRAGMA {name}"), DbHelper.Scalar(first, $"PRAGMA {name}"));
        }

        using var reopened = DbHelper.OpenFile(DatabasePath);
        Assert.Equal(DbHelper.Scalar(first, "PRAGMA user_version"), DbHelper.Scalar(reopened, "PRAGMA user_version"));
    }

    private SatsaviConnection OpenWithTable(string journalMode)
    {
        var connection = DbHelper.OpenFile(DatabasePath);
        DbHelper.Exec(connection, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        DbHelper.Exec(connection, "CREATE INDEX ti ON t(a)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1), (2)");
        return connection;
    }
}
