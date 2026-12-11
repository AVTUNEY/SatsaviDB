using System.Collections.Generic;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SubqueryErrorPropagationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void SubqueryThatHaltsWithAnError_FailsTheOuterStatement(int mode)
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(x NOT NULL)");

        var vdbe = new SatsaviDB.Execution.Vdbe { Db = connection };
        var builder = new VdbeBuilder(vdbe);
        int register = builder.AllocReg();
        builder.AllocCursor(1);
        if (mode <= 1)
            builder.AddOp2(Opcode.OpenEphemeral, 0, 1);
        int target = mode <= 1 ? 0 : register;
        builder.AddOp4Str(Opcode.SubQueryEval, target, mode, 0, "INSERT INTO t VALUES(NULL)");
        builder.AddOp2(Opcode.Integer, 7, register);
        builder.AddOp2(Opcode.ResultRow, register, 1);
        builder.AddOp0(Opcode.Halt);
        builder.SetNumCols(1);
        builder.FinalizeProgram();

        using var statement = new SatsaviStatement(vdbe);
        var error = Assert.Throws<SatsaviException>(() => statement.Step());
        Assert.Contains("NOT NULL constraint failed: t.x", error.Message);
    }

    [Theory]
    [InlineData("SELECT id FROM t WHERE x IN (SELECT y FROM s WHERE z = @p) ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE x NOT IN (SELECT y FROM s WHERE z = @p) ORDER BY id")]
    [InlineData("SELECT id, (SELECT count(*) FROM s WHERE z = @p) FROM t ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE EXISTS (SELECT 1 FROM s WHERE z = @p AND y = t.x) ORDER BY id")]
    [InlineData("SELECT * FROM (SELECT y FROM s WHERE z = @p) ORDER BY 1")]
    [InlineData("SELECT y FROM s WHERE z = @p UNION SELECT 99 ORDER BY 1")]
    [InlineData("WITH c AS (SELECT y FROM s WHERE z = @p) SELECT y FROM c ORDER BY 1")]
    [InlineData("SELECT ?1, (SELECT ?1)")]
    public void ParametersInsideSubqueries_MatchSqlite(string sql)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, x)",
            "CREATE TABLE s(y, z)",
            "INSERT INTO t VALUES(1, 10), (2, 20), (3, 30)",
            "INSERT INTO s VALUES(10, 'a'), (20, 'b'), (30, 'a')");

        var expected = new List<string>();
        using (var command = harness.Sqlite.CreateCommand())
        {
            command.CommandText = sql.Replace("?1", "@p");
            command.Parameters.AddWithValue("@p", "a");
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var values = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                    values.Add(System.Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!);
                expected.Add(string.Join("|", values));
            }
        }

        var actual = new List<string>();
        using (var command = harness.Satsavi.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("@p", "a");
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var values = new List<string>();
                for (int i = 0; i < reader.FieldCount; i++)
                    values.Add(System.Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!);
                actual.Add(string.Join("|", values));
            }
        }

        Assert.Equal(expected, actual);
    }
}
