using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WriterRoleReleaseTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WriterRoleReleaseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "writer-role.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    public static TheoryData<string, string> Modes => new()
    {
        { "delete", "full" },
        { "truncate", "normal" },
        { "wal", "full" },
        { "wal", "normal" },
    };

    [Theory]
    [MemberData(nameof(Modes))]
    public void IdleConnection_AfterAutocommitDdl_DoesNotBlockOtherWriters(string mode, string synchronous)
    {
        using SatsaviConnection first = Open(mode, synchronous);
        using SatsaviConnection second = Open(mode, synchronous);

        DbHelper.Exec(first, "CREATE TABLE t(x)");
        DbHelper.Exec(second, "INSERT INTO t VALUES(1)");
        DbHelper.Exec(first, "CREATE INDEX t_x ON t(x)");
        DbHelper.Exec(second, "CREATE TABLE u(y)");
        DbHelper.Exec(first, "INSERT INTO u VALUES(2)");
        DbHelper.Exec(first, "DROP INDEX t_x");
        DbHelper.Exec(second, "INSERT INTO t VALUES(3)");
        DbHelper.Exec(first, "ALTER TABLE u ADD COLUMN z");
        DbHelper.Exec(second, "INSERT INTO u VALUES(4, 5)");

        Assert.Equal("4", DbHelper.Scalar(first, "SELECT sum(x) FROM t"));
        Assert.Equal("5", DbHelper.Scalar(first, "SELECT z FROM u WHERE y = 4"));
        Assert.Equal("ok", DbHelper.Scalar(second, "PRAGMA integrity_check"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DdlRunThroughScalarAndReader_ReleasesWriterRole(string mode, string synchronous)
    {
        using SatsaviConnection first = Open(mode, synchronous);
        using SatsaviConnection second = Open(mode, synchronous);

        using (SatsaviCommand scalar = first.CreateCommand("CREATE TABLE t(x)"))
            scalar.ExecuteScalar();
        DbHelper.Exec(second, "INSERT INTO t VALUES(1)");

        using (SatsaviCommand command = first.CreateCommand("CREATE TABLE u(y)"))
        using (SatsaviDataReader reader = command.ExecuteReader())
        {
            Assert.False(reader.Read());
        }
        DbHelper.Exec(second, "INSERT INTO u VALUES(2)");

        Assert.Equal("1", DbHelper.Scalar(first, "SELECT count(*) FROM u"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ExplicitTransaction_KeepsWriterRoleUntilCommit(string mode, string synchronous)
    {
        using SatsaviConnection first = Open(mode, synchronous);
        using SatsaviConnection second = Open(mode, synchronous);
        DbHelper.Exec(first, "CREATE TABLE t(x)");

        DbHelper.Exec(first, "BEGIN");
        DbHelper.Exec(first, "CREATE TABLE u(y)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1)");
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(second, "INSERT INTO t VALUES(2)"));
        Assert.Equal(ResultCode.Busy, error.ResultCode);
        DbHelper.Exec(first, "COMMIT");

        DbHelper.Exec(second, "INSERT INTO t VALUES(2)");
        Assert.Equal("2", DbHelper.Scalar(first, "SELECT count(*) FROM t"));
    }

    [Fact]
    public void FailedBeginExclusive_ReleasesWriterRole()
    {
        using SatsaviConnection reader = Open("delete", "full");
        using SatsaviConnection failing = Open("delete", "full");
        using SatsaviConnection other = Open("delete", "full");
        DbHelper.Exec(reader, "CREATE TABLE t(x)");
        DbHelper.Exec(reader, "INSERT INTO t VALUES(1),(2)");

        using (SatsaviCommand command = reader.CreateCommand("SELECT x FROM t"))
        using (SatsaviDataReader rows = command.ExecuteReader())
        {
            Assert.True(rows.Read());
            var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(failing, "BEGIN EXCLUSIVE"));
            Assert.Equal(ResultCode.Busy, error.ResultCode);
        }

        DbHelper.Exec(other, "INSERT INTO t VALUES(3)");
        Assert.Equal("3", DbHelper.Scalar(failing, "SELECT count(*) FROM t"));
    }

    private SatsaviConnection Open(string mode, string synchronous)
    {
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        Assert.Equal(mode, DbHelper.Scalar(connection, $"PRAGMA journal_mode={mode}"));
        DbHelper.Exec(connection, $"PRAGMA synchronous={synchronous}");
        connection.BusyTimeout = 0;
        return connection;
    }
}
