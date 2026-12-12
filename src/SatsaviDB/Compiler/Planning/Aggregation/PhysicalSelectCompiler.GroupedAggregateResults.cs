using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void BuildGroupedHavingResultMaps(
        Select sel,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns,
        int resultBase,
        Dictionary<string, int> havingMap,
        Dictionary<Expr, int> havingExprMap)
    {
        foreach (var (ci, _, _, _, _) in aggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, resultExprs[ci].Expression, resultBase + ci);
            string? alias = resultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = resultBase + ci;
        }

        if (sel.GroupBy == null)
            return;

        for (int k = 0; k < sel.GroupBy.Count; k++)
        {
            int resultCol = k < groupKeyResultColumns.Length ? groupKeyResultColumns[k] : -1;
            if (resultCol < 0)
                continue;

            AddHavingResultMapping(havingMap, havingExprMap, sel.GroupBy[k], resultBase + resultCol);
            string? alias = resultExprs[resultCol].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = resultBase + resultCol;
            if (sel.GroupBy[k].Kind == ExprKind.Column && !string.IsNullOrEmpty(sel.GroupBy[k].Name))
                havingMap[sel.GroupBy[k].Name!] = resultBase + resultCol;
        }
    }

    private static void PrepareGroupedSorterDrainState(GroupedSorterDrainContext drain)
    {
        var sel = drain.Sel;
        var b = drain.Builder;
        var ctx = drain.CompileCtx;
        var resultExprs = drain.ResultExprs;
        var havingMap = drain.HavingMap;
        var havingExprMap = drain.HavingExprMap;

        havingMap.Clear();
        havingExprMap.Clear();
        drain.HiddenHavingAggs.Clear();

        for (int h = 0; h < drain.HiddenWrappedAggs.Count; h++)
        {
            int register = ctx.AllocTemp();
            b.AddOp2(Opcode.Null, 0, register);
            var (fn, argCount, star, argSlot, _, aggExpr) = drain.HiddenWrappedAggs[h];
            drain.HiddenWrappedAggs[h] = (fn, argCount, star, argSlot, register, aggExpr);
        }

        foreach (var (ci, _, _, _, _) in drain.AggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, resultExprs[ci].Expression, drain.ResultBase + ci);

            string? alias = resultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = drain.ResultBase + ci;
        }

        for (int k = 0; k < drain.NGroupBy; k++)
            AddHavingResultMapping(havingMap, havingExprMap, sel.GroupBy![k], drain.PrevKeyBase + k);

        foreach (var (_, _, _, _, register, aggExpr) in drain.HiddenWrappedAggs)
            AddHavingResultMapping(havingMap, havingExprMap, aggExpr, register);

        foreach (var (key, index) in drain.HiddenWrappedAggKeyMap)
        {
            if (index != -1)
                continue;

            foreach (var (ci, _, _, _, _) in drain.AggInfoList)
            {
                if (!string.Equals(StatementSerializer.ExprToSql(resultExprs[ci].Expression),
                        key, StringComparison.OrdinalIgnoreCase))
                    continue;

                havingMap[key] = drain.ResultBase + ci;
                break;
            }
        }

        foreach (var (ci, _) in drain.NonAggInfoList)
        {
            if (!drain.WrappedAggColSet.Contains(ci))
                continue;

            string? alias = resultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = drain.ResultBase + ci;
        }

        if (sel.Having != null)
        {
            var havingAggExprs = new List<Expr>();
            CollectAggCalls(sel.Having, havingAggExprs);
            var inSelectKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ci, _, _, _, _) in drain.AggInfoList)
                inSelectKeys.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));

            foreach (var aggExpr in havingAggExprs)
            {
                string key = StatementSerializer.ExprToSql(aggExpr);
                if (inSelectKeys.Contains(key) || havingMap.ContainsKey(key))
                    continue;

                string fn = aggExpr.Name ?? "count";
                bool countStar = fn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                 && aggExpr.Args?.Count == 1
                                 && aggExpr.Args[0].Kind == ExprKind.Star;
                if (!countStar)
                    continue;

                int register = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, register);
                havingMap[key] = register;
                havingExprMap[aggExpr] = register;
                drain.HiddenHavingAggs.Add((fn, register));
            }
        }
    }

    private static void EmitGroupedAggregateResults(PhysicalAggregateJoinTailContext tail)
    {
        if (tail.UseJoinHashAgg)
        {
            var hashHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var hashHavingExprMap = new Dictionary<Expr, int>();
            BuildGroupedHavingResultMaps(tail.Sel, tail.ResultExprs, tail.AggInfoList, tail.GroupKeyResultColumns,
                tail.ResultBase, hashHavingMap, hashHavingExprMap);

            EmitGroupAggResults(
                tail.Sel,
                tail.ResultBase,
                tail.NCols,
                tail.GroupAggStateId,
                tail.CompileCtx,
                tail.Builder,
                tail.GroupAggSpec!,
                hashHavingMap,
                tail.AggOutSorterCur,
                tail.NAggOrderBy,
                tail.AggOutSortBase,
                tail.Sel.OrderBy,
                tail.AggLimitReg,
                tail.AggOffsetReg,
                hashHavingExprMap);
        }

        if (tail.IsOuterKeyStreamingGroupBy || tail.UseJoinHashAgg)
            return;

        EmitGroupedSorterDrain(new GroupedSorterDrainContext
        {
            Sel = tail.Sel,
            Builder = tail.Builder,
            CompileCtx = tail.CompileCtx,
            ResultExprs = tail.ResultExprs,
            GroupSorterCur = tail.GroupSorterCursor,
            NGroupBy = tail.NGroupBy,
            TotalDataCols = tail.TotalDataCols,
            TotalAggSlots = tail.TotalAggSlots,
            TotalStoredNonAggSlots = tail.TotalStoredNonAggSlots,
            HiddenWrappedArgSlots = tail.HiddenWrappedArgSlots,
            ResultBase = tail.ResultBase,
            NCols = tail.NCols,
            AggInfoList = tail.AggInfoList,
            NonAggInfoList = tail.NonAggInfoList,
            GroupedStoredNonAggInfoList = tail.GroupedStoredNonAggInfoList,
            GroupedNonAggGroupKeyMap = tail.GroupedNonAggGroupKeyMap,
            HiddenWrappedAggs = tail.HiddenWrappedAggs,
            HiddenWrappedAggKeyMap = tail.HiddenWrappedAggKeyMap,
            WrappedAggColSet = tail.WrappedAggColSet,
            FilterSlotMap = tail.FilterSlotMap,
            AggOutSorterCur = tail.AggOutSorterCur,
            NAggOrderBy = tail.NAggOrderBy,
            AggOutSortBase = tail.AggOutSortBase,
            AggLimitReg = tail.AggLimitReg,
            AggOffsetReg = tail.AggOffsetReg
        });
    }

    private static void EmitGroupKeyChangeJump(VdbeBuilder b, int current, int changedLabel, int previous, string?[]? collations, int key)
    {
        string? collation = collations != null && key < collations.Length ? collations[key] : null;
        if (collation == null)
            b.AddOp3(Opcode.NeNull, current, changedLabel, previous);
        else
            b.AddOp4(Opcode.NeNull, current, changedLabel, previous, new P4Union { Z = collation }, P4Type.Static);
    }

    private static void EmitGroupedSorterFinalResult(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;
        var ctx = drain.CompileCtx;

        foreach (var (ci, fn, _, _, _) in drain.AggInfoList)
            b.AddOp4Str(Opcode.AggFinal, drain.ResultBase + ci, drain.ResultBase + ci, 0, fn);

        foreach (var (fn, register) in drain.HiddenHavingAggs)
            b.AddOp4Str(Opcode.AggFinal, register, register, 0, fn);

        foreach (var (fn, _, _, _, register, _) in drain.HiddenWrappedAggs)
            b.AddOp4Str(Opcode.AggFinal, register, register, 0, fn);

        if (drain.WrappedAggColSet.Count > 0)
        {
            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = drain.HavingMap;
            ctx.HavingResultExprMap = drain.HavingExprMap;
            foreach (var (ci, _) in drain.NonAggInfoList)
            {
                if (drain.WrappedAggColSet.Contains(ci))
                    ExprCompiler.Compile(drain.ResultExprs[ci].Expression!, drain.ResultBase + ci, ctx);
            }
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;
        }

        EmitHavingAndResult(drain.Sel, drain.ResultBase, drain.NCols, drain.GroupEndLabel, ctx, b, drain.HavingMap,
            drain.AggOutSorterCur, drain.NAggOrderBy, drain.AggOutSortBase, drain.Sel.OrderBy,
            drain.AggLimitReg, drain.AggOffsetReg, drain.HavingExprMap);
    }

    private static void EmitGroupedSorterAccumulateRow(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;

        foreach (var (ci, fn, na, star, slot) in drain.AggInfoList)
        {
            int actualArgCount = star ? 0 : na;
            int? filterSkip = null;
            if (drain.FilterSlotMap.TryGetValue(ci, out int filterSlot))
            {
                int filterReg = drain.DataRegBase + drain.TotalAggSlots + drain.TotalStoredNonAggSlots
                                + drain.HiddenWrappedArgSlots + filterSlot;
                filterSkip = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, filterReg, filterSkip.Value);
            }

            b.AddOp4Str(Opcode.AggStep, actualArgCount,
                actualArgCount > 0 ? drain.DataRegBase + slot : 0,
                drain.ResultBase + ci, fn);

            if (filterSkip.HasValue)
                b.ResolveLabel(filterSkip.Value);
        }

        foreach (var (fn, register) in drain.HiddenHavingAggs)
            b.AddOp4Str(Opcode.AggStep, 0, 0, register, fn);

        foreach (var (fn, argCount, star, argSlot, register, _) in drain.HiddenWrappedAggs)
        {
            int argBase = star
                ? 0
                : drain.DataRegBase + drain.TotalAggSlots + drain.TotalStoredNonAggSlots + argSlot;
            b.AddOp4Str(Opcode.AggStep, argCount, argBase, register, fn);
        }

        EmitGroupedSorterBareColumnLoad(drain);
    }

    private static void EmitGroupedSorterBareColumnLoad(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;
        int load = b.MakeLabel();
        int skip = b.MakeLabel();
        b.AddOp2(Opcode.If, drain.BareColumnLoadReg, load);
        if (drain.BareColumnDeciderReg >= 0)
            b.AddOp2(Opcode.AggSkipsBareColumns, drain.BareColumnDeciderReg, skip);
        else
            b.AddOp2(Opcode.Goto, 0, skip);
        b.ResolveLabel(load);
        foreach (var (ci, slot) in drain.GroupedStoredNonAggInfoList)
            b.AddOp2(Opcode.Copy, drain.DataRegBase + drain.TotalAggSlots + slot, drain.ResultBase + ci);
        foreach (var (ci, groupKeySlot) in drain.GroupedNonAggGroupKeyMap)
            b.AddOp2(Opcode.Copy, drain.CurKeyBase + groupKeySlot, drain.ResultBase + ci);
        b.AddOp2(Opcode.Integer, 0, drain.BareColumnLoadReg);
        b.ResolveLabel(skip);
    }

    private static int FindBareColumnDecider(GroupedSorterDrainContext drain)
    {
        string? decider = LastMinMaxAggregateKey(drain.Sel);
        if (decider == null)
            return -1;
        foreach (var (ci, _, _, _, _) in drain.AggInfoList)
        {
            if (string.Equals(StatementSerializer.ExprToSql(drain.ResultExprs[ci].Expression), decider,
                    StringComparison.OrdinalIgnoreCase))
                return drain.ResultBase + ci;
        }
        foreach (var (_, _, _, _, register, aggExpr) in drain.HiddenWrappedAggs)
        {
            if (string.Equals(StatementSerializer.ExprToSql(aggExpr), decider, StringComparison.OrdinalIgnoreCase))
                return register;
        }
        return -1;
    }

    private static string? LastMinMaxAggregateKey(Select select)
    {
        var calls = new List<Expr>();
        foreach (ResultColumn column in select.Columns)
        {
            if (column.Expression != null)
                CollectAggCalls(column.Expression, calls);
        }
        if (select.OrderBy != null)
        {
            foreach (OrderByItem item in select.OrderBy)
                CollectAggCalls(item.Expr, calls);
        }
        if (select.Having != null)
            CollectAggCalls(select.Having, calls);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? last = null;
        foreach (Expr call in calls)
        {
            string key = StatementSerializer.ExprToSql(call);
            if (seen.Add(key) && call.Args is { Count: 1 } && call.Name?.ToUpperInvariant() is "MIN" or "MAX")
                last = key;
        }
        return last;
    }

    private static void EmitGroupedSorterDrain(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;
        var ctx = drain.CompileCtx;

        b.AddOp1(Opcode.SorterSort, drain.GroupSorterCur);
        drain.GroupEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, drain.GroupSorterCur, drain.GroupEndLabel);

        drain.PrevKeyBase = ctx.AllocTemp(drain.NGroupBy);
        drain.CurKeyBase = ctx.AllocTemp(drain.NGroupBy);
        drain.FirstRowFlagReg = ctx.AllocTemp();
        drain.BareColumnLoadReg = ctx.AllocTemp();
        drain.DataRegBase = ctx.AllocTemp(Math.Max(drain.TotalDataCols, 1));
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp2(Opcode.Null, 0, drain.PrevKeyBase + k);
        b.AddOp2(Opcode.Integer, 1, drain.FirstRowFlagReg);

        PrepareGroupedSorterDrainState(drain);
        drain.BareColumnDeciderReg = FindBareColumnDecider(drain);

        EmitGroupedSorterDrainLoop(drain);

        b.ResolveLabel(drain.GroupEndLabel);
    }

    private static void EmitGroupedSorterDrainLoop(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;

        int grpReadTop = b.Vdbe.NOp;
        b.AddOp3(Opcode.SorterKeys, drain.GroupSorterCur, drain.CurKeyBase, drain.NGroupBy);

        int grpAccLabel = b.MakeLabel();
        int grpNewLabel = b.MakeLabel();
        b.AddOp2(Opcode.If, drain.FirstRowFlagReg, grpNewLabel);

        int grpChangedLabel = b.MakeLabel();
        var keyCollations = drain.Sel.GroupBy is { Count: > 0 } ? GroupKeyCollations(drain.Sel.GroupBy, drain.CompileCtx) : null;
        for (int k = 0; k < drain.NGroupBy; k++)
            EmitGroupKeyChangeJump(b, drain.CurKeyBase + k, grpChangedLabel, drain.PrevKeyBase + k, keyCollations, k);
        b.AddOp2(Opcode.Goto, 0, grpAccLabel);

        b.ResolveLabel(grpChangedLabel);
        EmitGroupedSorterFinalResult(drain);

        for (int i = 0; i < drain.NCols; i++)
            b.AddOp2(Opcode.Null, 0, drain.ResultBase + i);

        b.ResolveLabel(grpNewLabel);
        b.AddOp2(Opcode.Integer, 0, drain.FirstRowFlagReg);
        b.AddOp2(Opcode.Integer, 1, drain.BareColumnLoadReg);
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp2(Opcode.SCopy, drain.CurKeyBase + k, drain.PrevKeyBase + k);

        b.ResolveLabel(grpAccLabel);

        if (drain.TotalDataCols > 0)
            b.AddOp3(Opcode.SorterData, drain.GroupSorterCur, drain.DataRegBase, drain.TotalDataCols);

        EmitGroupedSorterAccumulateRow(drain);

        b.AddOp2(Opcode.SorterNext, drain.GroupSorterCur, grpReadTop);

        EmitGroupedSorterFinalResult(drain);
    }

    private static void EmitGroupAggResults(
        Select sel,
        int resultBase,
        int nCols,
        int groupAggStateId,
        CompileContext ctx,
        VdbeBuilder b,
        GroupAggSpec groupAggSpec,
        Dictionary<string, int> havingMap,
        int aggOutSorterCur = -1,
        int nAggOrderBy = 0,
        int aggOutSortBase = -1,
        List<OrderByItem>? orderBy = null,
        int limitReg = -1,
        int offsetReg = -1,
        Dictionary<Expr, int>? havingExprMap = null)
    {
        int hashEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.GroupAggRewind, groupAggStateId, hashEndLabel);
        int hashReadTop = b.Vdbe.NOp;
        for (int i = 0; i < nCols; i++)
            b.AddOp2(Opcode.Null, 0, resultBase + i);
        b.AddOp4(Opcode.GroupAggLoad, groupAggStateId, resultBase, 0,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
        EmitHavingAndResult(sel, resultBase, nCols, hashEndLabel, ctx, b, havingMap,
            aggOutSorterCur, nAggOrderBy, aggOutSortBase, orderBy, limitReg, offsetReg, havingExprMap);
        b.AddOp2(Opcode.GroupAggNext, groupAggStateId, hashReadTop);
        b.ResolveLabel(hashEndLabel);
    }
}
