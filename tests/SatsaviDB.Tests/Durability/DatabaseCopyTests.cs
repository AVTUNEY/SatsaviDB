using Xunit;

namespace SatsaviDB.Tests;

public sealed class DatabaseCopyTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");

    public DatabaseCopyTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_directory);

    [Theory]
    [InlineData("wal", false)]
    [InlineData("wal", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public void Copy_IsCompleteAndOnlyABackupWaitsForReadTransactions(string journalMode, bool vacuumInto)
    {
        string source = Path.Combine(_directory, "source.satsavi");
        string target = Path.Combine(_directory, "target.satsavi");
        using var writer = DbHelper.OpenFile(source);
        DbHelper.Exec(writer, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(writer, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)");
        DbHelper.Exec(writer, "CREATE INDEX tb ON t(b)");
        DbHelper.Exec(writer, "INSERT INTO t(b) VALUES ('first'), ('second')");
        using var reader = DbHelper.OpenFile(source);
        DbHelper.Exec(reader, "BEGIN");
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
        if (journalMode == "wal")
            DbHelper.Exec(writer, "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 500) INSERT INTO t(b) SELECT 'row ' || x FROM c");

        if (vacuumInto)
        {
            DbHelper.Exec(writer, $"VACUUM INTO '{target}'");
            DbHelper.Exec(reader, "COMMIT");
        }
        else
        {
            Assert.Equal((int)ResultCode.Busy,
                Assert.Throws<SatsaviException>(() => writer.BackupDatabase(target)).SatsaviErrorCode);
            Assert.Empty(Directory.GetFiles(_directory, "*target*"));
            DbHelper.Exec(reader, "COMMIT");
            writer.BackupDatabase(target);
        }

        string expected = DbHelper.Scalar(writer, "SELECT count(*) || ' ' || sum(length(b)) FROM t")!;
        using var copy = DbHelper.OpenFile(target);
        Assert.Equal(expected, DbHelper.Scalar(copy, "SELECT count(*) || ' ' || sum(length(b)) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(copy, "PRAGMA integrity_check"));
        DbHelper.Exec(writer, "INSERT INTO t(b) VALUES ('still writable')");
        DbHelper.Exec(copy, "INSERT INTO t(b) VALUES ('independent')");
    }

    [Fact]
    public void VacuumInto_RefusesExistingFilesTransactionsAndUnknownDatabases()
    {
        string existing = Path.Combine(_directory, "existing.db");
        File.WriteAllText(existing, "keep me");
        string target = Path.Combine(_directory, "target.satsavi");
        using var connection = DbHelper.OpenFile(Path.Combine(_directory, "source.satsavi"));
        DbHelper.Exec(connection, "CREATE TABLE t(a)");

        Assert.Equal("output file already exists", Failure(connection, $"VACUUM INTO '{existing}'"));
        Assert.Equal("keep me", File.ReadAllText(existing));
        Assert.Equal("non-text filename", Failure(connection, "VACUUM INTO NULL"));
        Assert.Equal("unknown database nosuch", Failure(connection, $"VACUUM nosuch INTO '{target}'"));
        DbHelper.Exec(connection, "BEGIN");
        Assert.Equal("cannot VACUUM from within a transaction", Failure(connection, $"VACUUM INTO '{target}'"));
        DbHelper.Exec(connection, "ROLLBACK");
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void VacuumInto_CopiesAnAttachedDatabase()
    {
        string target = Path.Combine(_directory, "target.satsavi");
        using var connection = DbHelper.OpenFile(Path.Combine(_directory, "source.satsavi"));
        DbHelper.Exec(connection, $"ATTACH '{Path.Combine(_directory, "other.satsavi")}' AS other");
        DbHelper.Exec(connection, "CREATE TABLE other.t(a)");
        DbHelper.Exec(connection, "INSERT INTO other.t VALUES (7)");
        DbHelper.Exec(connection, $"VACUUM other INTO '{target}'");

        using var copy = DbHelper.OpenFile(target);
        Assert.Equal("7", DbHelper.Scalar(copy, "SELECT a FROM t"));
    }

    private static string Failure(SatsaviConnection connection, string sql)
        => Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, sql)).Message;
}
