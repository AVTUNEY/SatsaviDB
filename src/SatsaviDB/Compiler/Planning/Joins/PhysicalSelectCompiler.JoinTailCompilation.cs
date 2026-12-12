using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalJoinLoopTailContext
    {
        public VdbeBuilder Builder = null!;
        public List<(int cursor, int endLabel)> CursorMap = [];
        public List<int> LoopTops = [];
        public InnerJoinLoopInputs? InnerInputs;
        public InnerJoinLoopFrame? InnerFrame;
        public int OuterAdvanceLabel;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
    }

    private static void EmitPhysicalJoinLoopTail(PhysicalJoinLoopTailContext tail)
    {
        var b = tail.Builder;
        if (tail.CursorMap.Count == 0)
            return;

        if (tail.InnerInputs != null && tail.InnerFrame != null)
            EmitInnerJoinLoopTails(tail.InnerInputs, tail.InnerFrame, tail.CursorMap, b);

        var (cursor, endLabel) = tail.CursorMap[0];
        b.ResolveLabel(tail.OuterAdvanceLabel);
        int nextCursor = tail.OuterIndexCursor >= 0 ? tail.OuterIndexCursor : cursor;
        b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[0]);

        if (tail.OuterInValueCursor >= 0)
        {
            b.ResolveLabel(tail.OuterInValueAdvanceLabel);
            b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
        }

        b.ResolveLabel(endLabel);
    }

    private static void EmitPhysicalOrderedSorterRow(
        Select sel,
        List<ResultColumn> resultExprs,
        int sorterCursor,
        int sortBase,
        int nOrderBy,
        int nCols,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int k = 0; k < nOrderBy; k++)
            ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
        for (int k = 0; k < nCols; k++)
            ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
        b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
    }
}
