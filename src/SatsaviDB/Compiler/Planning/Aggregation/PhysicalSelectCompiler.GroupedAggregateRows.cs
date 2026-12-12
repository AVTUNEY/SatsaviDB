using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void EmitGroupedAggregateRow(GroupedAggregateRowEmissionContext emission)
    {
        var sel = emission.Sel;
        var b = emission.Builder;
        var ctx = emission.CompileCtx;
        var resultExprs = emission.ResultExprs;

        if (emission.IsOuterKeyStreamingGroupBy)
        {
            b.AddOp2(Opcode.Integer, 1, emission.StreamingGroupRowsReg);
            foreach (var (ci, fn, na, star, _) in emission.AggInfoList)
            {
                int actualArgCount = star ? 0 : na;
                if (actualArgCount > 0)
                {
                    int argReg = ctx.AllocTemp(actualArgCount);
                    for (int j = 0; j < actualArgCount; j++)
                    {
                        var argExpr = resultExprs[ci].Expression!.Args![j];
                        if (emission.ColumnRegs == null && emission.IndexProbeRowidOnly[1] &&
                            TryCompileIndexProbeRowidArg(argExpr, emission.CursorMap[1].cursor,
                                emission.IdxProbeCursor[1], argReg + j, ctx, b))
                            continue;

                        if (emission.ColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(argExpr, argReg + j, ctx, emission.ColumnRegs);
                        else
                            ExprCompiler.Compile(argExpr, argReg + j, ctx);
                    }

                    b.AddOp4Str(Opcode.AggStep, actualArgCount, argReg, emission.ResultBase + ci, fn);
                }
                else
                {
                    b.AddOp4Str(Opcode.AggStep, 0, 0, emission.ResultBase + ci, fn);
                }
            }

            return;
        }

        if (emission.UseJoinHashAgg)
        {
            EmitGroupAggStep(sel, b, ctx, resultExprs, emission.NGroupBy,
                emission.GroupKeyBase, emission.GroupArgBase, emission.GroupAggStateId,
                emission.GroupAggSpec!, emission.ColumnRegs);
            return;
        }

        EmitGroupedSorterInsertRow(
            sel,
            b,
            ctx,
            resultExprs,
            emission.NGroupBy,
            emission.GroupSortBase,
            emission.GroupSorterCursor,
            emission.TotalSorterCols,
            emission.TotalAggSlots,
            emission.TotalStoredNonAggSlots,
            emission.HiddenWrappedArgSlots,
            emission.AggInfoList,
            emission.GroupedStoredNonAggInfoList,
            emission.HiddenWrappedAggs,
            emission.FilterSlotMap,
            emission.ColumnRegs);
    }

    private static void EmitGroupedSorterInsertRow(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int nGroupBy,
        int grpSortBase,
        int groupSorterCur,
        int totalSorterCols,
        int totalAggSlots,
        int totalStoredNonAggSlots,
        int hiddenWrappedArgSlots,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> groupedStoredNonAggInfoList,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        Dictionary<int, int> filterSlotMap,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int k = 0; k < nGroupBy; k++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], grpSortBase + k, ctx, columnRegs);
            else
                ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
        }

        foreach (var (ci, _, na, star, slot) in aggInfoList)
        {
            int actualArgCount = star ? 0 : na;
            for (int j = 0; j < actualArgCount; j++)
            {
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Args![j],
                        grpSortBase + nGroupBy + slot + j, ctx, columnRegs);
                else
                    ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                        grpSortBase + nGroupBy + slot + j, ctx);
            }
        }

        foreach (var (ci, slot) in groupedStoredNonAggInfoList)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!,
                    grpSortBase + nGroupBy + totalAggSlots + slot, ctx, columnRegs);
            else
                ExprCompiler.Compile(resultExprs[ci].Expression!,
                    grpSortBase + nGroupBy + totalAggSlots + slot, ctx);
        }

        foreach (var (_, argCount, star, argSlot, _, aggExpr) in hiddenWrappedAggs)
        {
            if (star || aggExpr.Args == null)
                continue;

            for (int j = 0; j < argCount && j < aggExpr.Args.Count; j++)
            {
                int targetReg = grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + argSlot + j;
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(aggExpr.Args[j], targetReg, ctx, columnRegs);
                else
                    ExprCompiler.Compile(aggExpr.Args[j], targetReg, ctx);
            }
        }

        int filterBaseOffset = nGroupBy + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots;
        foreach (var (ci, filterSlot) in filterSlotMap)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Filter!,
                    grpSortBase + filterBaseOffset + filterSlot, ctx, columnRegs);
            else
                ExprCompiler.Compile(resultExprs[ci].Expression!.Filter!,
                    grpSortBase + filterBaseOffset + filterSlot, ctx);
        }

        b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
    }

}
