using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CompilerTierMarkerTests : IDisposable
{
    private readonly SatsaviConnection _conn = DbHelper.OpenTemporaryFile();

    public CompilerTierMarkerTests()
    {
        DbHelper.Exec(_conn, "CREATE TABLE tm(id INTEGER PRIMARY KEY, v)");
        DbHelper.Exec(_conn, "INSERT INTO tm VALUES (1, 10), (2, 20)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SingleTableProjection_IsMarkedAsPhysicalPlanTier()
    {
        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT v FROM tm WHERE id = 1");
        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "general select compiler");
    }

    [Fact]
    public void JoinQuery_IsMarkedAsGeneralTier()
    {
        var explain = DbHelper.Query(_conn, "EXPLAIN SELECT a.v, b.v FROM tm a JOIN tm b ON a.id = b.id");
        Assert.Contains(explain, r => r[1] == "Noop" && r[5] == "general select compiler");
        Assert.DoesNotContain(explain, r => r[1] == "Noop" && r[5] == "physical-plan compiler");
    }
}
