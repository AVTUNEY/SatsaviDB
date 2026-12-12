using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void EmitStreamingGroupByAggregate(
        Select sel,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        int nCols,
        ref int cursorCount,
        int resultBase,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        int nGroupBy,
        IndexInfo? streamingGroupByIndex,
        QueryPlan? streamingGroupByIndexPlan,
        int streamingGroupByKeyOffset,
        bool isRowidStreamingGroupBy,
        bool isCoveringGroupBy,
        int aggLimitReg,
        int aggOffsetReg)
    {
        int gbScanCsr;
        if (isRowidStreamingGroupBy)
        {
            gbScanCsr = cursorMap[0].cursor;
        }
        else
        {
            gbScanCsr = cursorCount++;
            b.AllocCursor(gbScanCsr + 1);
            b.AddOp4Str(Opcode.OpenIndex, gbScanCsr, 0, 0, streamingGroupByIndex!.Name);
        }

        foreach (var (ci, fn, _, star, _) in aggInfoList)
        {
            if (star && string.Equals(fn, "count", StringComparison.OrdinalIgnoreCase))
                b.AddOp2(Opcode.Integer, 0, resultBase + ci);
            else
                b.AddOp2(Opcode.Null, 0, resultBase + ci);
        }

        int prevGbBase = ctx.AllocTemp(nGroupBy);
        int curGbBase = ctx.AllocTemp(nGroupBy);
        int firstRowFlagS = ctx.AllocTemp();
        for (int k = 0; k < nGroupBy; k++) b.AddOp2(Opcode.Null, 0, prevGbBase + k);
        b.AddOp2(Opcode.Integer, 1, firstRowFlagS);

        var havingMapS = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var havingExprMapS = new Dictionary<Expr, int>();
        foreach (var (ciH, _, _, _, _) in aggInfoList)
        {
            AddHavingResultMapping(havingMapS, havingExprMapS, resultExprs[ciH].Expression, resultBase + ciH);
            string? ha = resultExprs[ciH].Alias;
            if (!string.IsNullOrEmpty(ha)) havingMapS[ha] = resultBase + ciH;
        }

        for (int k = 0; k < nGroupBy; k++)
        {
            AddHavingResultMapping(havingMapS, havingExprMapS, sel.GroupBy![k], prevGbBase + k);
            if (sel.GroupBy![k].Name != null) havingMapS[sel.GroupBy![k].Name!] = prevGbBase + k;
        }

        int gbEndLabel = b.MakeLabel();
        int gbScanEndLabel = b.MakeLabel();
        int? streamingPrefixStop = null;
        int streamingPrefixCols = 0;
        if (!isRowidStreamingGroupBy && streamingGroupByIndexPlan?.IndexPrefixTerms is { Count: > 0 } prefixTerms)
        {
            streamingPrefixCols = prefixTerms.Count;
            int prefixReg = ctx.AllocTemp(streamingPrefixCols);
            for (int i = 0; i < prefixTerms.Count; i++)
                ExprCompiler.Compile(prefixTerms[i].ValueExpr, prefixReg + i, ctx);
            b.AddOp4Int(Opcode.SeekGE, gbScanCsr, gbScanEndLabel, prefixReg, streamingPrefixCols);
            streamingPrefixStop = prefixReg;
        }
        else
        {
            b.AddOp2(Opcode.Rewind, gbScanCsr, gbScanEndLabel);
        }

        int gbLoopTop = b.Vdbe.NOp;
        if (streamingPrefixStop.HasValue)
            b.AddOp4Int(Opcode.IdxGT, gbScanCsr, gbScanEndLabel, streamingPrefixStop.Value, streamingPrefixCols);

        int gbSkipRowLabel = b.MakeLabel();
        bool streamingIndexCoversWhere = streamingGroupByIndexPlan != null &&
            streamingGroupByIndexPlan.RemainingTerms.Count == 0;
        if (sel.Where != null && !streamingIndexCoversWhere)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, gbSkipRowLabel);
        }

        if (isCoveringGroupBy && isRowidStreamingGroupBy)
        {
            for (int k = 0; k < nGroupBy; k++)
                ExprCompiler.Compile(sel.GroupBy![k], curGbBase + k, ctx);
        }
        else if (isCoveringGroupBy)
        {
            for (int k = 0; k < nGroupBy; k++)
                b.AddOp3(Opcode.Column, gbScanCsr, streamingGroupByKeyOffset + k, curGbBase + k);
        }
        else
        {
            if (!isRowidStreamingGroupBy)
            {
                int gbRowidTmp = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, gbScanCsr, gbRowidTmp);
                b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, gbEndLabel, gbRowidTmp);
            }

            for (int k = 0; k < nGroupBy; k++)
                ExprCompiler.Compile(sel.GroupBy![k], curGbBase + k, ctx);
        }

        int gbAccLabel = b.MakeLabel();
        b.AddOp2(Opcode.If, firstRowFlagS, gbAccLabel);

        int gbChangedLabel = b.MakeLabel();
        for (int k = 0; k < nGroupBy; k++)
            b.AddOp3(Opcode.NeNull, curGbBase + k, gbChangedLabel, prevGbBase + k);
        b.AddOp2(Opcode.Goto, 0, gbAccLabel);

        b.ResolveLabel(gbChangedLabel);
        foreach (var (ci3, fn3, _, star3Final, _) in aggInfoList)
        {
            if (!(star3Final && string.Equals(fn3, "count", StringComparison.OrdinalIgnoreCase)))
                b.AddOp4Str(Opcode.AggFinal, resultBase + ci3, resultBase + ci3, 0, fn3);
        }

        EmitHavingAndResult(sel, resultBase, nCols, gbEndLabel, ctx, b, havingMapS,
            -1, 0, -1, null, aggLimitReg, aggOffsetReg, havingExprMapS);
        foreach (var (ci3, fn3, _, star3, _) in aggInfoList)
        {
            if (star3 && string.Equals(fn3, "count", StringComparison.OrdinalIgnoreCase))
                b.AddOp2(Opcode.Integer, 0, resultBase + ci3);
            else
                b.AddOp2(Opcode.Null, 0, resultBase + ci3);
        }

        b.ResolveLabel(gbAccLabel);
        b.AddOp2(Opcode.Integer, 0, firstRowFlagS);
        for (int k = 0; k < nGroupBy; k++)
            b.AddOp2(Opcode.SCopy, curGbBase + k, prevGbBase + k);
        if (isCoveringGroupBy)
        {
            foreach (var (ci2, _) in nonAggInfoList)
            {
                var e2 = resultExprs[ci2].Expression;
                int gbSlot = 0;
                for (int k = 0; k < nGroupBy; k++)
                {
                    if (string.Equals(sel.GroupBy![k].Name, e2?.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        gbSlot = k;
                        break;
                    }
                }

                b.AddOp2(Opcode.SCopy, curGbBase + gbSlot, resultBase + ci2);
            }
        }
        else
        {
            foreach (var (ci2, _) in nonAggInfoList)
                ExprCompiler.Compile(resultExprs[ci2].Expression!, resultBase + ci2, ctx);
        }

        foreach (var (ci4, fn4, na4, star4, _) in aggInfoList)
        {
            if (star4 && string.Equals(fn4, "count", StringComparison.OrdinalIgnoreCase))
            {
                b.AddOp2(Opcode.AddImm, resultBase + ci4, 1);
                continue;
            }

            int actualNA = star4 ? 0 : na4;
            if (actualNA > 0)
            {
                int argReg = ctx.AllocTemp(actualNA);
                for (int j = 0; j < actualNA; j++)
                    ExprCompiler.Compile(resultExprs[ci4].Expression!.Args![j], argReg + j, ctx);
                b.AddOp4Str(Opcode.AggStep, actualNA, argReg, resultBase + ci4, fn4);
            }
            else
            {
                b.AddOp4Str(Opcode.AggStep, 0, 0, resultBase + ci4, fn4);
            }
        }

        b.ResolveLabel(gbSkipRowLabel);
        b.AddOp2(Opcode.Next, gbScanCsr, gbLoopTop);

        b.ResolveLabel(gbScanEndLabel);
        int afterFinalSL = b.MakeLabel();
        b.AddOp2(Opcode.If, firstRowFlagS, afterFinalSL);
        foreach (var (ci6, fn6, _, star6Final, _) in aggInfoList)
        {
            if (!(star6Final && string.Equals(fn6, "count", StringComparison.OrdinalIgnoreCase)))
                b.AddOp4Str(Opcode.AggFinal, resultBase + ci6, resultBase + ci6, 0, fn6);
        }

        EmitHavingAndResult(sel, resultBase, nCols, afterFinalSL, ctx, b, havingMapS,
            -1, 0, -1, null, aggLimitReg, aggOffsetReg, havingExprMapS);
        b.ResolveLabel(afterFinalSL);
        b.ResolveLabel(gbEndLabel);
    }
}
