using System;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SelectPipelineTests : IDisposable
{
    private readonly SatsaviConnection _conn = DbHelper.OpenMemory();

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SupportedSingleTableSelect_UsesPhysicalCompilerMarkerOnly()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pipeline_users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO pipeline_users VALUES (1, 'Alice')");

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT name FROM pipeline_users WHERE id = 1");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void ConstantRowSelect_UsesPhysicalCompilerMarkerOnly()
    {
        var rows = DbHelper.Query(_conn, "SELECT 1 + 2");

        Assert.Single(rows);
        Assert.Equal(new[] { "3" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT 1 + 2");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void ConstantRowSelect_AppliesWhereAndLimitThroughPhysicalCompiler()
    {
        Assert.Empty(DbHelper.Query(_conn, "SELECT 1 WHERE 0"));
        Assert.Empty(DbHelper.Query(_conn, "SELECT 1 LIMIT 0"));
        Assert.Empty(DbHelper.Query(_conn, "SELECT 1 LIMIT 1 OFFSET 1"));

        var rows = DbHelper.Query(_conn, "SELECT 7 WHERE 1 LIMIT 1 OFFSET 0");

        Assert.Single(rows);
        Assert.Equal(new[] { "7" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT 7 WHERE 1 LIMIT 1 OFFSET 0");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
    }

    [Fact]
    public void UnsupportedPhysicalSelect_UsesLegacyCompilerMarker()
    {
        var rows = DbHelper.Query(_conn, "SELECT value FROM (SELECT 42 AS value) AS s");

        Assert.Single(rows);
        Assert.Equal(new[] { "42" }, rows[0]);

        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT value FROM (SELECT 42 AS value) AS s");

        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "legacy-select compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
    }
}
