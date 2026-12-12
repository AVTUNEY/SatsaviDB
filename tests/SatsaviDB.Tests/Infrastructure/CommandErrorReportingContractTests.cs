using Xunit;

namespace SatsaviDB.Tests;

public sealed class CommandErrorReportingContractTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public void WalBackpressureTimeout_IsReportedAsWalHardLimit(int busyTimeout)
    {
        var (writer, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(writer, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(writer, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(writer, "CREATE TABLE bounded(id INTEGER PRIMARY KEY, value TEXT)");
            writer.Checkpoint(SatsaviCheckpointMode.Truncate);
            DbHelper.Exec(writer, "INSERT INTO bounded VALUES (1, 'one')");

            using SatsaviConnection readerConnection = DbHelper.OpenFile(Path.Combine(tempDir, "test.satsavi"));
            using SatsaviCommand command = readerConnection.CreateCommand("SELECT * FROM bounded");
            using SatsaviDataReader reader = command.ExecuteReader();
            Assert.True(reader.Read());

            writer.WalMaxFrames = 1;
            writer.BusyTimeout = busyTimeout;
            SatsaviException error = Assert.Throws<SatsaviException>(
                () => writer.ExecuteNonQuery("INSERT INTO bounded VALUES (2, 'blocked')"));

            Assert.Equal(ResultCode.Busy, error.ResultCode);
            Assert.Contains("WAL hard limit", error.Message);
            Assert.DoesNotContain("another process", error.Message);
        }
        finally
        {
            writer.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData("INSERT INTO n VALUES (NULL, 1, 2)")]
    [InlineData("INSERT INTO n VALUES (1, -1, 3)")]
    [InlineData("INSERT INTO n VALUES (1, 1, 1)")]
    public void ScriptFailure_KeepsTheStatementErrorCodes(string failing)
    {
        using SatsaviConnection connection = OpenMemory();
        connection.ExecuteNonQuery("CREATE TABLE n(x NOT NULL, y CHECK (y > 0), z INTEGER PRIMARY KEY)");
        connection.ExecuteNonQuery("INSERT INTO n VALUES (1, 1, 1)");

        SatsaviException single = Assert.Throws<SatsaviException>(() => connection.ExecuteNonQuery(failing));
        SatsaviException script = Assert.Throws<SatsaviException>(
            () => connection.ExecuteNonQuery("INSERT INTO n VALUES (1, 1, 10); " + failing));

        Assert.Equal(single.Message, script.Message);
        Assert.Equal(single.SatsaviErrorCode, script.SatsaviErrorCode);
        Assert.Equal(single.SatsaviExtendedErrorCode, script.SatsaviExtendedErrorCode);
    }

    [Fact]
    public void Script_SeesSchemaCommittedByAnotherConnection()
    {
        var (first, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(first, "PRAGMA journal_mode=WAL");
            Assert.Equal(0L, first.ExecuteScalar("SELECT count(*) FROM satsavi_master"));
            using (SatsaviConnection second = DbHelper.OpenFile(Path.Combine(tempDir, "test.satsavi")))
                second.ExecuteNonQuery("CREATE TABLE late(x)");

            Assert.Equal(0, first.ExecuteNonQuery("SELECT count(*) FROM late; SELECT x FROM late"));
        }
        finally
        {
            first.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData("BEGIN", "cannot start a transaction within a transaction", true)]
    [InlineData("COMMIT", "cannot commit - no transaction is active", false)]
    [InlineData("ROLLBACK", "cannot rollback - no transaction is active", false)]
    public void SqlTransactionControlErrors_UseSqliteCodeAndKeepTheCause(string sql, string message, bool inTransaction)
    {
        using SatsaviConnection connection = OpenMemory();
        if (inTransaction)
            connection.ExecuteNonQuery("BEGIN");

        SatsaviException error = Assert.Throws<SatsaviException>(() => connection.ExecuteNonQuery(sql));

        Assert.Equal(message, error.Message);
        Assert.Equal(ResultCode.Error, error.ResultCode);
        Assert.Equal((int)ResultCode.Error, error.SatsaviExtendedErrorCode);
        Assert.IsType<InvalidOperationException>(error.InnerException);
    }

    [Fact]
    public void CommandTransaction_FromAnotherConnectionIsRejected()
    {
        using SatsaviConnection owner = OpenMemory();
        using SatsaviConnection other = OpenMemory();
        using SatsaviTransaction transaction = other.BeginTransaction();
        using SatsaviCommand command = owner.CreateCommand("SELECT 1");
        command.Transaction = transaction;

        Assert.Throws<InvalidOperationException>(() => command.ExecuteScalar());
        Assert.Throws<InvalidOperationException>(() => command.ExecuteNonQuery());
        Assert.Throws<InvalidOperationException>(() => command.ExecuteReader());
        command.Transaction = null;
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void CommandTransaction_ThatHasCompletedIsRejected()
    {
        using SatsaviConnection connection = OpenMemory();
        connection.ExecuteNonQuery("CREATE TABLE t(x)");
        SatsaviTransaction transaction = connection.BeginTransaction();
        using SatsaviCommand command = connection.CreateCommand("INSERT INTO t VALUES (1)");
        command.Transaction = transaction;
        Assert.Equal(1, command.ExecuteNonQuery());
        transaction.Commit();

        InvalidOperationException error = Assert.Throws<InvalidOperationException>(() => command.ExecuteNonQuery());
        Assert.Equal("Transaction is no longer active.", error.Message);
        Assert.Equal(1L, connection.ExecuteScalar("SELECT count(*) FROM t"));
    }

    [Fact]
    public void CommandTransaction_ActiveOnTheSameConnectionIsAccepted()
    {
        using SatsaviConnection connection = OpenMemory();
        connection.ExecuteNonQuery("CREATE TABLE t(x)");
        using SatsaviTransaction transaction = connection.BeginTransaction();
        using var command = new SatsaviCommand("INSERT INTO t VALUES (1)", connection, transaction);

        Assert.Equal(1, command.ExecuteNonQuery());
        transaction.Rollback();
        Assert.Equal(0L, connection.ExecuteScalar("SELECT count(*) FROM t"));
    }

    private static SatsaviConnection OpenMemory()
    {
        var connection = new SatsaviConnection(":memory:");
        connection.Open();
        return connection;
    }
}
