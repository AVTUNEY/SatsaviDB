using SatsaviDB.Vdbe;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ConfirmedPerformanceRegressionTests
{
    [Fact]
    public void Reopen_PreservesColumnMetadataAndRowidSeekPlan()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), $"satsavidb-schema-reopen-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "reopen.satsavi");
        try
        {
            using (var connection = new SatsaviConnection(path))
            {
                connection.Open();
                connection.ExecuteNonQuery(
                    "CREATE TABLE reopen_rows(" +
                    "id INTEGER PRIMARY KEY, value TEXT NOT NULL, amount INTEGER DEFAULT 7)");
                connection.ExecuteNonQuery("INSERT INTO reopen_rows(id, value) VALUES (1, 'one')");
            }

            using var reopened = new SatsaviConnection(path);
            reopened.Open();
            var table = reopened.Schema.FindTable("reopen_rows");
            Assert.NotNull(table);
            Assert.True(table.Columns[0].PrimaryKey);
            Assert.True(table.Columns[1].NotNull);
            Assert.NotNull(table.Columns[2].DefaultExpr);

            var details = reopened.ExecuteQuery(
                    "EXPLAIN QUERY PLAN SELECT value FROM reopen_rows WHERE id = 1")
                .Select(row => Convert.ToString(row.Values.ElementAt(3)) ?? string.Empty)
                .ToArray();
            Assert.Contains(details, detail =>
                detail.Contains("ROWID", StringComparison.OrdinalIgnoreCase) ||
                detail.Contains("INTEGER PRIMARY KEY", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public void ExecuteQuery_ReturnsEveryRow()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE rows_test(id INTEGER PRIMARY KEY, value TEXT)");
        connection.ExecuteNonQuery(
            "INSERT INTO rows_test VALUES (1, 'a'), (2, 'b'), (3, 'c')");

        var rows = connection.ExecuteQuery(
            "SELECT id, value FROM rows_test ORDER BY id");

        Assert.Equal(3, rows.Count);
        Assert.Equal([1L, 2L, 3L], rows.Select(row => row["id"]));
        Assert.Equal(["a", "b", "c"], rows.Select(row => row["value"]));
    }

    [Fact]
    public void Reader_ThrowsWhenExecutionFailsAfterReturningARow()
    {
        var vdbe = new SatsaviDB.Vdbe.Vdbe();
        var builder = new VdbeBuilder(vdbe);
        int resultRegister = builder.AllocReg();
        builder.AddOp2(Opcode.Integer, 1, resultRegister);
        builder.AddOp2(Opcode.ResultRow, resultRegister, 1);
        builder.AddOp4Str(Opcode.Halt, (int)ResultCode.Constraint, 0, 0, "forced failure");
        builder.SetNumCols(1);
        builder.FinalizeProgram();

        using var statement = new SatsaviStatement(vdbe);
        using var reader = new SatsaviDataReader(statement, static () => { });

        Assert.True(reader.Read());
        var error = Assert.Throws<SatsaviException>(() => reader.Read());
        Assert.NotEqual((int)ResultCode.OK, error.SatsaviErrorCode);
        Assert.Contains("forced failure", error.Message);
    }

    [Fact]
    public void ExecuteScalar_ThrowsForMutationError()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery(
            "CREATE TABLE scalar_error(id INTEGER PRIMARY KEY, value TEXT UNIQUE)");
        connection.ExecuteNonQuery("INSERT INTO scalar_error VALUES (1, 'duplicate')");

        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO scalar_error VALUES (2, 'duplicate') RETURNING id";

        var error = Assert.Throws<SatsaviException>(() => command.ExecuteScalar());
        Assert.NotEqual((int)ResultCode.OK, error.SatsaviErrorCode);
        Assert.Equal(1L, connection.ExecuteScalar("SELECT COUNT(*) FROM scalar_error"));
    }

    [Fact]
    public void TriggerOpcodes_ReuseTheirCompiledCommandWithinOneExecution()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE trigger_audit(value INTEGER)");

        var vdbe = new SatsaviDB.Vdbe.Vdbe
        {
            Db = connection,
            Btree = connection.Btree,
        };
        var builder = new VdbeBuilder(vdbe);
        const string encoded = "\x01\x02INSERT INTO trigger_audit VALUES (1)";
        for (int i = 0; i < 200; i++)
            builder.AddOp4Str(Opcode.VCallStmt, 0, 0, 0, encoded);
        builder.AddOp0(Opcode.Halt);
        builder.FinalizeProgram();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var statement = new SatsaviStatement(vdbe))
        {
            while (statement.Step() == StepResult.Row)
            {
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(200L,
            connection.ExecuteScalar("SELECT COUNT(*) FROM trigger_audit"));
        Assert.True(allocated < 500_000,
            $"Repeated trigger opcodes allocated {allocated:N0} bytes.");
    }

    [Fact]
    public void TableStatistics_AreScopedToEachDatabaseSchema()
    {
        using var first = new SatsaviConnection(":memory:");
        using var second = new SatsaviConnection(":memory:");
        first.Open();
        second.Open();
        first.ExecuteNonQuery("CREATE TABLE shared_name(id INTEGER)");
        second.ExecuteNonQuery("CREATE TABLE shared_name(id INTEGER)");
        first.ExecuteNonQuery("INSERT INTO shared_name VALUES (1)");
        second.ExecuteNonQuery(
            "INSERT INTO shared_name VALUES (1), (2), (3), (4), (5)");

        first.RefreshTableStatistics();
        long? firstRows = first.Schema.FindTable("shared_name")?.Statistics?.RowCount;
        second.RefreshTableStatistics();

        Assert.Equal(1, firstRows);
        Assert.Equal(1, first.Schema.FindTable("shared_name")?.Statistics?.RowCount);
        Assert.Equal(5, second.Schema.FindTable("shared_name")?.Statistics?.RowCount);
    }
}
