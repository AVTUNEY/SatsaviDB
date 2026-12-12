using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CopyOpcodeOwnershipTests
{
    [Fact]
    public void Copy_KeepsItsValueWhenTheSourceBufferIsRewritten()
    {
        Assert.Equal("abcd|wxyz", RunCopyProgram(Opcode.Copy, moveCount: 0));
    }

    [Fact]
    public void Move_TransfersTheBufferInsteadOfReturningItToThePool()
    {
        Assert.Equal("abcd|wxyz", RunCopyProgram(Opcode.Move, moveCount: 1));
    }

    private static string RunCopyProgram(Opcode copyOpcode, int moveCount)
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        var vdbe = new SatsaviDB.Execution.Vdbe { Db = connection };
        var builder = new VdbeBuilder(vdbe);
        int left = builder.AllocReg();
        int right = builder.AllocReg();
        int source = builder.AllocReg();
        int copy = builder.AllocReg();
        builder.AddOp4Str(Opcode.String8, 0, left, 0, "ab");
        builder.AddOp4Str(Opcode.String8, 0, right, 0, "cd");
        builder.AddOp3(Opcode.Concat, left, right, source);
        builder.AddOp3(copyOpcode, source, copy, moveCount);
        builder.AddOp4Str(Opcode.String8, 0, left, 0, "wx");
        builder.AddOp4Str(Opcode.String8, 0, right, 0, "yz");
        builder.AddOp3(Opcode.Concat, left, right, source);
        builder.AddOp2(Opcode.ResultRow, source, 1);
        builder.AddOp2(Opcode.ResultRow, copy, 1);
        builder.AddOp0(Opcode.Halt);
        builder.SetNumCols(1);
        builder.FinalizeProgram();

        using var statement = new SatsaviStatement(vdbe);
        Assert.Equal(StepResult.Row, statement.Step());
        string first = statement.ColumnText(0) ?? "null";
        Assert.Equal(StepResult.Row, statement.Step());
        string second = statement.ColumnText(0) ?? "null";
        return second + "|" + first;
    }
}
