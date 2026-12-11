using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalDirectJoinTailContext
    {
        public Select Sel = null!;
        public int DistinctSetReg = -1;
        public int DistinctKeyReg = -1;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public List<int> LoopTops = [];
        public int[] MatchedRegs = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinMatchTop = [];
        public int[] HashJoinNoMatchLabel = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int[] DeferredIndexProbeLoopTop = [];
        public int BaseReg;
        public int NCols;
        public int OffsetReg;
        public int LimitReg;
        public int LimitHitLabel;
        public int OuterAdvanceLabel;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
    }

    private sealed class PhysicalOrderedJoinTailContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public List<int> LoopTops = [];
        public int[] MatchedRegs = [];
        public Expr?[] JoinOnConds = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinMatchTop = [];
        public int[] HashJoinNoMatchLabel = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int SorterCursor;
        public int SortBase;
        public int NOrderBy;
        public int NCols;
        public int OuterAdvanceLabel;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
    }

    private static void EmitPhysicalDirectJoinLoopTail(PhysicalDirectJoinTailContext tail)
    {
        var b = tail.Builder;

        for (int i = tail.CursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = tail.CursorMap[i];
            if (i > 0 && tail.LoopTops[i] == -2)
            {
                b.AddOp2(Opcode.NextHashMatch, tail.HashJoinHtId[i], tail.HashJoinMatchReg[i]);
                b.AddOp2(Opcode.If, tail.HashJoinMatchReg[i], tail.HashJoinMatchTop[i]);
                if (tail.MatchedRegs[i] >= 0)
                {
                    EmitPhysicalDirectOuterNullResult(tail.ResultExprs, tail.Sel.Where, tail.MatchedRegs[i],
                        cursor, tail.BaseReg, tail.NCols, tail.OffsetReg, tail.LimitReg, tail.LimitHitLabel,
                        tail.CompileCtx, b, tail.HashJoinNoMatchLabel[i], tail.DistinctSetReg, tail.DistinctKeyReg);
                }
                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                if (tail.MatchedRegs[i] >= 0)
                {
                    EmitPhysicalDirectOuterNullResult(tail.ResultExprs, tail.Sel.Where, tail.MatchedRegs[i],
                        cursor, tail.BaseReg, tail.NCols, tail.OffsetReg, tail.LimitReg, tail.LimitHitLabel,
                        tail.CompileCtx, b, null, tail.DistinctSetReg, tail.DistinctKeyReg);
                }
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -3)
            {
                b.AddOp2(Opcode.Next, tail.IdxProbeCursor[i], tail.DeferredIndexProbeLoopTop[i]);
                b.ResolveLabel(endLabel);
                continue;
            }

            if (i == 0)
                b.ResolveLabel(tail.OuterAdvanceLabel);

            int nextCursor = i == 0 && tail.OuterIndexCursor >= 0
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;
            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);

            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && tail.LoopTops[i] != -2)
            {
                EmitPhysicalDirectOuterNullResult(tail.ResultExprs, tail.Sel.Where, tail.MatchedRegs[i],
                    cursor, tail.BaseReg, tail.NCols, tail.OffsetReg, tail.LimitReg, tail.LimitHitLabel,
                    tail.CompileCtx, b, null, tail.DistinctSetReg, tail.DistinctKeyReg);
            }
        }
    }

    private static void EmitPhysicalOrderedSorterRow(PhysicalOrderedJoinTailContext tail)
    {
        for (int k = 0; k < tail.NOrderBy; k++)
            ExprCompiler.Compile(tail.Sel.OrderBy![k].Expr, tail.SortBase + k, tail.CompileCtx);
        for (int k = 0; k < tail.NCols; k++)
            ExprCompiler.Compile(tail.ResultExprs[k].Expression!, tail.SortBase + tail.NOrderBy + k, tail.CompileCtx);
        tail.Builder.AddOp3(Opcode.SorterInsert, tail.SorterCursor, tail.SortBase, tail.NOrderBy + tail.NCols);
    }

    private static void EmitPhysicalOrderedOuterNullSorterRow(
        PhysicalOrderedJoinTailContext tail,
        int cursor,
        int matchedReg,
        int? noMatchLabel = null)
    {
        var b = tail.Builder;
        int afterNull = b.MakeLabel();
        b.AddOp2(Opcode.If, matchedReg, afterNull);
        if (noMatchLabel.HasValue)
            b.ResolveLabel(noMatchLabel.Value);
        b.AddOp2(Opcode.NullRow, cursor, 0);
        if (tail.Sel.Where != null)
        {
            int nullCondReg = tail.CompileCtx.AllocTemp();
            ExprCompiler.Compile(tail.Sel.Where, nullCondReg, tail.CompileCtx);
            b.AddOp2(Opcode.IfNot, nullCondReg, afterNull);
        }
        EmitPhysicalOrderedSorterRow(tail);
        b.ResolveLabel(afterNull);
    }

    private static void EmitPhysicalOrderedJoinLoopTail(PhysicalOrderedJoinTailContext tail)
    {
        var b = tail.Builder;

        for (int i = tail.CursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = tail.CursorMap[i];
            if (i > 0 && tail.LoopTops[i] == -2)
            {
                b.AddOp2(Opcode.NextHashMatch, tail.HashJoinHtId[i], tail.HashJoinMatchReg[i]);
                b.AddOp2(Opcode.If, tail.HashJoinMatchReg[i], tail.HashJoinMatchTop[i]);
                if (tail.MatchedRegs[i] >= 0)
                    EmitPhysicalOrderedOuterNullSorterRow(tail, cursor, tail.MatchedRegs[i], tail.HashJoinNoMatchLabel[i]);
                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                if (tail.MatchedRegs[i] >= 0)
                    EmitPhysicalOrderedOuterNullSorterRow(tail, cursor, tail.MatchedRegs[i]);
                continue;
            }

            if (i == 0)
                b.ResolveLabel(tail.OuterAdvanceLabel);

            int nextCursor = i == 0 && tail.OuterIndexCursor >= 0
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;
            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);

            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && tail.LoopTops[i] != -2)
                EmitPhysicalOrderedOuterNullSorterRow(tail, cursor, tail.MatchedRegs[i]);
        }

        for (int i = 1; i < tail.CursorMap.Count; i++)
        {
            var fromItem = tail.Sel.From[i];
            if ((fromItem.Join & JoinType.Full) == 0)
                continue;

            int leftCursor = tail.CursorMap[i - 1].cursor;
            int rightCursor = tail.CursorMap[i].cursor;
            EmitPhysicalFullOuterUnmatchedRows(leftCursor, rightCursor, tail.JoinOnConds[i], tail.CompileCtx, b,
                () => EmitPhysicalOrderedSorterRow(tail));
        }
    }
}
