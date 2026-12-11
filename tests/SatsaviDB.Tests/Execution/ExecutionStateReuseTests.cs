using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Memory;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ExecutionStateReuseTests
{
    [Fact]
    public void CloneTemplate_ResetsEveryRegisterFieldOfAReusedClone()
    {
        var template = new Vdbe { AMem = new Mem[3], AVar = new Mem[2] };
        Vdbe first = template.CloneTemplate();
        byte[] previousOwnerBytes = [1, 2, 3];
        first.AMem[1] = new Mem { Z = previousOwnerBytes, N = 3, Flags = MemFlags.Null, Obj = new object(), I = 7 };
        first.AVar[0] = new Mem { Z = previousOwnerBytes, N = 3, Flags = MemFlags.Int, XDel = static _ => { } };
        first.ReturnObjectToPool();

        Vdbe second = template.CloneTemplate();

        Assert.Same(first, second);
        foreach (Mem register in second.AMem)
            AssertPristine(register);
        foreach (Mem variable in second.AVar)
            AssertPristine(variable);
    }

    [Fact]
    public void BindingTextAfterABlob_DoesNotWriteIntoTheCallersArray()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        byte[] callerBlob = [1, 2, 3, 4, 5, 6, 7, 8];
        using SatsaviCommand command = connection.CreateCommand("SELECT typeof(@p), length(@p)");
        SatsaviParameter parameter = command.Parameters.AddWithValue("@p", callerBlob);
        Assert.Equal("blob", command.ExecuteScalar());

        parameter.Value = "XYZ";
        Assert.Equal("text", command.ExecuteScalar());
        parameter.Value = "a-text-value-longer-than-the-blob";
        Assert.Equal("text", command.ExecuteScalar());

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, callerBlob);
    }

    [Fact]
    public void ReboundText_ReplacesThePreviousTextCompletely()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using SatsaviCommand command = connection.CreateCommand("SELECT @p || '|'");
        SatsaviParameter parameter = command.Parameters.AddWithValue("@p", "a-long-first-value");
        Assert.Equal("a-long-first-value|", command.ExecuteScalar());

        parameter.Value = "short";
        Assert.Equal("short|", command.ExecuteScalar());
        parameter.Value = "\u00e9t\u00e9";
        Assert.Equal("\u00e9t\u00e9|", command.ExecuteScalar());
    }

    [Fact]
    public void ReexecutedCommand_EvaluatesScalarSubqueryAgainstCurrentData()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(x INTEGER)");
        DbHelper.Exec(connection, "CREATE TABLE u(y INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1)");
        DbHelper.Exec(connection, "INSERT INTO u VALUES (10)");
        using SatsaviCommand query = connection.CreateCommand("SELECT y, (SELECT max(x) FROM t) FROM u");
        query.Prepare();
        Assert.Equal(1L, ReadSecondColumn(query));

        DbHelper.Exec(connection, "INSERT INTO t VALUES (99)");

        Assert.Equal(99L, ReadSecondColumn(query));
    }

    [Fact]
    public void ReexecutedCommand_EvaluatesInSubqueryAgainstCurrentData()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(x INTEGER)");
        DbHelper.Exec(connection, "CREATE TABLE u(y INTEGER)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1)");
        DbHelper.Exec(connection, "INSERT INTO u VALUES (1), (2)");
        using SatsaviCommand query = connection.CreateCommand(
            "SELECT count(*) FROM u WHERE y + 0 IN (SELECT x + 0 FROM t)");
        query.Prepare();
        Assert.Equal(1L, query.ExecuteScalar());

        DbHelper.Exec(connection, "INSERT INTO t VALUES (2)");

        Assert.Equal(2L, query.ExecuteScalar());
    }

    [Fact]
    public void ReturningAStatementWithInSubqueries_HandsEachPooledSetBackOnce()
    {
        using (var connection = new SatsaviConnection(":memory:"))
        {
            connection.Open();
            DbHelper.Exec(connection, "CREATE TABLE t(x INTEGER)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES (1), (2)");
            using SatsaviCommand query = connection.CreateCommand(
                "SELECT count(*) FROM t WHERE x + 0 IN (SELECT x + 0 FROM t) AND x - 0 IN (SELECT x + 0 FROM t)");
            Assert.Equal(2L, query.ExecuteScalar());
        }

        var rented = new List<EphemeralStringSet>();
        try
        {
            for (int i = 0; i < 8; i++)
            {
                EphemeralStringSet set = EphemeralSetPool.Rent();
                Assert.DoesNotContain(rented, existing => ReferenceEquals(existing, set));
                rented.Add(set);
            }
        }
        finally
        {
            foreach (EphemeralStringSet set in rented)
                EphemeralSetPool.Return(set);
        }
    }

    private static object? ReadSecondColumn(SatsaviCommand command)
    {
        using SatsaviDataReader reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return reader.GetValue(1);
    }

    private static void AssertPristine(Mem mem)
    {
        Assert.Equal(MemFlags.Null, mem.Flags);
        Assert.Null(mem.Z);
        Assert.Equal(0, mem.N);
        Assert.Null(mem.Obj);
        Assert.Null(mem.XDel);
        Assert.Null(mem.RowSet);
        Assert.Equal(0L, mem.I);
    }
}
