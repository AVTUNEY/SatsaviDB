using System.Buffers.Binary;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RollbackModeChangeDetectionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public RollbackModeChangeDetectionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "rollback.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    public static TheoryData<string> RollbackModes => new() { "delete", "truncate", "persist" };

    [Theory]
    [MemberData(nameof(RollbackModes))]
    public void SecondConnection_SeesTableAndRowsCreatedByFirst(string mode)
    {
        using SatsaviConnection first = OpenInMode(mode);
        using SatsaviConnection second = OpenInMode(mode);
        Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM satsavi_master"));

        DbHelper.Exec(first, "CREATE TABLE t(x)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1)");

        Assert.Equal("1", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
    }

    [Theory]
    [MemberData(nameof(RollbackModes))]
    public void CreateIfNotExists_AfterOtherConnectionsCreate_WritesNoDuplicateCatalogRow(string mode)
    {
        using (SatsaviConnection first = OpenInMode(mode))
        using (SatsaviConnection second = OpenInMode(mode))
        {
            Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM satsavi_master"));
            DbHelper.Exec(first, "CREATE TABLE t(x)");
            DbHelper.Exec(first, "INSERT INTO t VALUES(1)");

            DbHelper.Exec(second, "CREATE TABLE IF NOT EXISTS t(x)");
            var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(second, "CREATE TABLE t(x)"));
            Assert.Equal("table t already exists", error.Message);
            DbHelper.Exec(second, "INSERT INTO t VALUES(2)");
            Assert.Equal("2", DbHelper.Scalar(first, "SELECT count(*) FROM t"));
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM satsavi_master"));
        Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
    }

    [Theory]
    [MemberData(nameof(RollbackModes))]
    public void SecondConnection_SeesInPlaceUpdateAndDroppedTable(string mode)
    {
        using SatsaviConnection first = OpenInMode(mode);
        using SatsaviConnection second = OpenInMode(mode);
        DbHelper.Exec(first, "CREATE TABLE t(x)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1)");
        Assert.Equal("1", DbHelper.Scalar(second, "SELECT x FROM t"));

        DbHelper.Exec(first, "UPDATE t SET x = 2");
        Assert.Equal("2", DbHelper.Scalar(second, "SELECT x FROM t"));

        DbHelper.Exec(first, "DROP TABLE t");
        DbHelper.Exec(first, "CREATE TABLE t(a, b)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(7, 8)");
        Assert.Equal("8", DbHelper.Scalar(second, "SELECT b FROM t"));
    }

    public static TheoryData<string, string> ExplicitTransactionCases => new()
    {
        { "delete", "BEGIN" },
        { "delete", "BEGIN IMMEDIATE" },
        { "truncate", "BEGIN" },
        { "persist", "BEGIN EXCLUSIVE" },
        { "wal", "BEGIN" },
        { "wal", "BEGIN IMMEDIATE" },
    };

    [Theory]
    [MemberData(nameof(ExplicitTransactionCases))]
    public void ExplicitTransaction_SeesSchemaCommittedBeforeBegin(string mode, string begin)
    {
        using SatsaviConnection first = OpenInMode(mode);
        using SatsaviConnection second = OpenInMode(mode);
        Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM satsavi_master"));
        DbHelper.Exec(first, "CREATE TABLE t(x)");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1)");

        DbHelper.Exec(second, begin);
        Assert.Equal("1", DbHelper.Scalar(second, "SELECT count(*) FROM t"));
        DbHelper.Exec(second, "COMMIT");
    }

    [Theory]
    [MemberData(nameof(RollbackModes))]
    public void EveryCommit_IncrementsFileChangeCounter(string mode)
    {
        using SatsaviConnection connection = OpenInMode(mode);
        DbHelper.Exec(connection, "CREATE TABLE t(x)");
        uint before = ReadFileChangeCounter();
        DbHelper.Exec(connection, "INSERT INTO t VALUES(1)");
        uint afterInsert = ReadFileChangeCounter();
        DbHelper.Exec(connection, "UPDATE t SET x = 2");
        uint afterUpdate = ReadFileChangeCounter();

        Assert.Equal(before + 1, afterInsert);
        Assert.Equal(afterInsert + 1, afterUpdate);
    }

    private SatsaviConnection OpenInMode(string mode)
    {
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        connection.BusyTimeout = 2000;
        Assert.Equal(mode, DbHelper.Scalar(connection, $"PRAGMA journal_mode={mode}"));
        return connection;
    }

    private uint ReadFileChangeCounter()
    {
        using FileStream stream = new(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] header = new byte[100];
        stream.ReadExactly(header);
        return BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24));
    }
}
