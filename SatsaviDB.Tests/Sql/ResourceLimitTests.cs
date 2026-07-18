using Xunit;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;

namespace SatsaviDB.Tests;

public sealed class ResourceLimitTests
{
    [Fact]
    public void Prepare_EnforcesSqlLengthBeforeNormalization()
    {
        using var connection = OpenMemory();
        connection.ResourceLimits.MaxSqlLength = 12;

        using var accepted = connection.Prepare("SELECT 1");
        var error = Assert.Throws<SatsaviException>(() => connection.Prepare("SELECT        1"));

        Assert.Equal((int)ResultCode.TooBig, error.SatsaviErrorCode);
        Assert.Contains("maximum length", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parser_EnforcesColumnFunctionVariableAndCompoundLimits()
    {
        using var connection = OpenMemory();
        connection.ResourceLimits.MaxColumn = 2;
        connection.ResourceLimits.MaxFunctionArg = 2;
        connection.ResourceLimits.MaxVariableNumber = 2;
        connection.ResourceLimits.MaxCompoundSelect = 2;

        Assert.Equal(1L, connection.ExecuteScalar("SELECT 1, 2"));
        AssertTooBig(connection, "SELECT 1, 2, 3");
        AssertTooBig(connection, "SELECT coalesce(NULL, NULL, 3)");
        AssertTooBig(connection, "SELECT ?3");
        AssertTooBig(connection, "SELECT 1 UNION SELECT 2 UNION SELECT 3");
    }

    [Fact]
    public void Parser_EnforcesConfiguredExpressionDepth()
    {
        using var connection = OpenMemory();
        connection.ResourceLimits.MaxExprDepth = 8;

        AssertTooBig(connection, "SELECT ((((((((((1))))))))))");
        Assert.Equal(1L, connection.ExecuteScalar("SELECT ((1))"));
    }

    [Fact]
    public void LoweredLimits_AreAppliedEvenWhenStatementWasCached()
    {
        using var connection = OpenMemory();
        Assert.Equal(1L, connection.ExecuteScalar("SELECT 1, 2"));

        connection.ResourceLimits.MaxColumn = 1;

        AssertTooBig(connection, "SELECT 1, 2");
    }

    [Fact]
    public void Attach_EnforcesConfiguredDatabaseCount()
    {
        using var connection = OpenMemory();
        connection.ResourceLimits.MaxAttached = 1;

        connection.ExecuteNonQuery("ATTACH DATABASE ':memory:' AS first_db");
        var error = Assert.Throws<SatsaviException>(() =>
            connection.ExecuteNonQuery("ATTACH DATABASE ':memory:' AS second_db"));

        Assert.Equal((int)ResultCode.TooBig, error.SatsaviErrorCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SortTemporaryMemory_EnforcesBudgetAndReleasesAfterFailure(bool queryLimit)
    {
        using var connection = OpenMemory();
        connection.ExecuteNonQuery("CREATE TABLE budget_rows(id INTEGER PRIMARY KEY, value TEXT)");
        connection.ExecuteNonQuery("BEGIN");
        for (int i = 0; i < 100; i++)
            connection.ExecuteNonQuery($"INSERT INTO budget_rows VALUES ({i}, 'value-{100 - i:D4}')");
        connection.ExecuteNonQuery("COMMIT");

        if (queryLimit)
            connection.ResourceLimits.QueryMemoryLimitBytes = 1_024;
        else
            connection.ResourceLimits.ConnectionMemoryLimitBytes = 1_024;

        var error = Assert.Throws<SatsaviException>(() =>
            DbHelper.Column(connection, "SELECT value FROM budget_rows ORDER BY value"));
        Assert.Equal((int)ResultCode.NoMem, error.SatsaviErrorCode);

        connection.ResourceLimits.QueryMemoryLimitBytes = 0;
        connection.ResourceLimits.ConnectionMemoryLimitBytes = 0;
        var rows = DbHelper.Column(connection, "SELECT value FROM budget_rows ORDER BY value");
        Assert.Equal(100, rows.Count);
        Assert.Equal("value-0001", rows[0]);
        Assert.Equal(0, connection.TemporaryMemoryBytes);
        Assert.True(connection.PeakTemporaryMemoryBytes > 0);
    }

    [Fact]
    public void HashTableMemory_UsesSharedBudgetAndReleasesOnClear()
    {
        var limits = new SatsaviResourceLimits { QueryMemoryLimitBytes = 75 };
        var budget = new ExecutionMemoryBudget(limits);
        var table = new HashJoinTable(16);
        budget.BeginQuery();
        table.AttachMemoryBudget(budget);

        table.Insert(1, new RowData { RowId = 1, EstimatedMemoryUsage = 50 });
        var error = Assert.Throws<SatsaviException>(() =>
            table.Insert(2, new RowData { RowId = 2, EstimatedMemoryUsage = 50 }));
        Assert.Equal((int)ResultCode.NoMem, error.SatsaviErrorCode);

        table.Clear();
        Assert.Equal(0, budget.ConnectionBytes);
        Assert.Equal(0, budget.QueryBytes);
        budget.EndQuery();
    }

    [Fact]
    public void GroupAggregationMemory_UsesBudgetAndRecoversAfterFailure()
    {
        using var connection = OpenMemory();
        connection.ExecuteNonQuery("CREATE TABLE budget_groups(id INTEGER PRIMARY KEY, category TEXT)");
        connection.ExecuteNonQuery("BEGIN");
        for (int i = 0; i < 100; i++)
            connection.ExecuteNonQuery($"INSERT INTO budget_groups VALUES ({i}, 'category-{i:D4}')");
        connection.ExecuteNonQuery("COMMIT");

        connection.ResourceLimits.QueryMemoryLimitBytes = 1_024;
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(connection,
            "SELECT category, COUNT(*) FROM budget_groups GROUP BY category"));
        Assert.Equal((int)ResultCode.NoMem, error.SatsaviErrorCode);

        connection.ResourceLimits.QueryMemoryLimitBytes = 0;
        Assert.Equal(100, DbHelper.Query(connection,
            "SELECT category, COUNT(*) FROM budget_groups GROUP BY category").Count);
        Assert.Equal(0, connection.TemporaryMemoryBytes);
    }

    private static SatsaviConnection OpenMemory()
    {
        var connection = new SatsaviConnection(":memory:");
        connection.Open();
        return connection;
    }

    private static void AssertTooBig(SatsaviConnection connection, string sql)
    {
        var error = Assert.Throws<SatsaviException>(() => connection.ExecuteScalar(sql));
        Assert.Equal((int)ResultCode.TooBig, error.SatsaviErrorCode);
    }
}
