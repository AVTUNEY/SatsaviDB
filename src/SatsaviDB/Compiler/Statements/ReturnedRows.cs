using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class ReturnedRows
{
    private const int Cursor = 96;

    internal static void EmitOpen(List<ResultColumn>? returning, VdbeBuilder b)
    {
        if (returning is not { Count: > 0 })
            return;
        b.AllocCursor(Cursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, Cursor, returning.Count);
    }

    internal static void EvaluateSubqueriesForEachRow(VdbeBuilder b, int firstOp)
    {
        for (int i = firstOp; i < b.Vdbe.NOp; i++)
        {
            if (b.Vdbe.AOp[i].Opcode == Opcode.SubQueryEval)
                b.Vdbe.AOp[i].P2 |= VdbeExecutor.SubqueryResultChanges;
        }
    }

    internal static void EmitStore(int valueBase, int valueCount, CompileContext ctx)
    {
        int recordReg = ctx.AllocTemp();
        int rowidReg = ctx.AllocTemp();
        ctx.Builder.AddOp3(Opcode.MakeRecord, valueBase, valueCount, recordReg);
        ctx.Builder.AddOp3(Opcode.NewRowid, Cursor, rowidReg, 0);
        ctx.Builder.AddOp3(Opcode.Insert, Cursor, recordReg, rowidReg);
    }

    internal static void EmitReturn(List<ResultColumn>? returning, VdbeBuilder b)
    {
        if (returning is not { Count: > 0 })
            return;
        int valueBase = b.AllocReg(returning.Count);
        int end = b.MakeLabel();
        b.AddOp3(Opcode.FkCheck, 0, 0, ForeignKeyTiming.EndOfStatement);
        b.AddOp2(Opcode.Rewind, Cursor, end);
        int next = b.Vdbe.NOp;
        for (int i = 0; i < returning.Count; i++)
            b.AddOp3(Opcode.Column, Cursor, i, valueBase + i);
        b.AddOp3(Opcode.ResultRow, valueBase, returning.Count, 0);
        b.AddOp2(Opcode.Next, Cursor, next);
        b.ResolveLabel(end);
    }
}
