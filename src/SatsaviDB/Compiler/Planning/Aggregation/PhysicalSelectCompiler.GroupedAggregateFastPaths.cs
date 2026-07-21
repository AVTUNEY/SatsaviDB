using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void EmitGroupAggStep(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int nGroupBy,
        int groupKeyBase,
        int groupArgBase,
        int groupAggStateId,
        GroupAggSpec groupAggSpec,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)>? hiddenWrappedAggs = null)
    {
        if (groupAggSpec.DirectCursor >= 0)
        {
            b.AddOp4(Opcode.GroupAggStep, groupAggStateId, groupKeyBase, groupArgBase,
                new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
            return;
        }

        for (int k = 0; k < nGroupBy; k++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], groupKeyBase + k, ctx, columnRegs);
            else
                ExprCompiler.Compile(sel.GroupBy![k], groupKeyBase + k, ctx);
        }

        var emittedArgSlots = groupAggSpec.ArgSlotCount > 0 ? new bool[groupAggSpec.ArgSlotCount] : [];
        foreach (var fn in groupAggSpec.Functions)
        {
            if (fn.ArgCount <= 0)
                continue;

            Expr aggregateExpr = fn.ResultColumnIndex < resultExprs.Count
                ? resultExprs[fn.ResultColumnIndex].Expression!
                : hiddenWrappedAggs![fn.ResultColumnIndex - resultExprs.Count].aggExpr;
            var args = aggregateExpr.Args!;
            for (int j = 0; j < fn.ArgCount; j++)
            {
                int slot = fn.ArgOffset + j;
                if ((uint)slot >= (uint)emittedArgSlots.Length || emittedArgSlots[slot])
                    continue;
                emittedArgSlots[slot] = true;
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(args[j], groupArgBase + slot, ctx, columnRegs);
                else
                    ExprCompiler.Compile(args[j], groupArgBase + slot, ctx);
            }
        }

        b.AddOp4(Opcode.GroupAggStep, groupAggStateId, groupKeyBase, groupArgBase,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
    }

    private static void EmitHashGroupByFastPath(
        Select sel,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        int nGroupBy,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int aggOutSorterCur,
        int nAggOrderBy,
        int aggOutSortBase,
        int aggLimitReg,
        int aggOffsetReg,
        ref int cursorCount)
    {
        int groupAggStateId = cursorCount++;
        var groupAggSpec = BuildGroupAggSpec(groupAggStateId, nGroupBy, resultExprs,
            aggInfoList, groupKeyResultColumns, hiddenWrappedAggs);
        ConfigureDirectSingleTableGroupAgg(sel, ctx, cursorMap, resultExprs,
            hiddenWrappedAggs, groupAggSpec);

        b.AddOp4(Opcode.GroupAggOpen, groupAggStateId, 0, 0,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);

        int groupKeyBase = ctx.AllocTemp(nGroupBy);
        int groupArgBase = groupAggSpec.ArgSlotCount > 0 ? ctx.AllocTemp(groupAggSpec.ArgSlotCount) : 0;

        b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
        int hashLoopTop = b.Vdbe.NOp;

        int hashSkipLabel = b.MakeLabel();
        if (sel.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, hashSkipLabel);
        }

        EmitGroupAggStep(sel, b, ctx, resultExprs, nGroupBy,
            groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec,
            hiddenWrappedAggs: hiddenWrappedAggs);
        b.ResolveLabel(hashSkipLabel);

        b.AddOp2(Opcode.Next, cursorMap[0].cursor, hashLoopTop);
        b.ResolveLabel(cursorMap[0].endLabel);

        var hashHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hashHavingExprMap = new Dictionary<Expr, int>();
        BuildGroupedHavingResultMaps(sel, resultExprs, aggInfoList, groupKeyResultColumns,
            resultBase, hashHavingMap, hashHavingExprMap);
        for (int i = 0; i < hiddenWrappedAggs.Count; i++)
            AddHavingResultMapping(hashHavingMap, hashHavingExprMap,
                hiddenWrappedAggs[i].aggExpr, resultBase + resultExprs.Count + i);

        EmitGroupAggResults(sel, resultBase, nCols, groupAggStateId, ctx, b, groupAggSpec,
            hashHavingMap, aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy,
            aggLimitReg, aggOffsetReg, hashHavingExprMap);
    }

    private static void ConfigureDirectSingleTableGroupAgg(
        Select sel,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        GroupAggSpec spec)
    {
        if (cursorMap.Count != 1 ||
            ctx.Tables.Count != 1 ||
            ctx.Tables[0].Table.IsFts5 ||
            ctx.Tables[0].Table.IsRTree ||
            ctx.Tables[0].Table.IsFts5Vocab ||
            spec.KeyCount != 1 ||
            spec.ArgSlotCount != 1 ||
            spec.FastShape == GroupAggFastShape.None ||
            sel.GroupBy is not { Count: 1 } ||
            sel.GroupBy[0].Kind != ExprKind.Column)
        {
            return;
        }

        var (keyCursor, keyColumn, keyInfo) = ctx.ResolveColumnFull(
            sel.GroupBy[0].TableName, sel.GroupBy[0].Name ?? "");
        if (keyCursor != cursorMap[0].cursor || keyInfo == null ||
            keyInfo.IsGenerated || keyInfo.DefaultExpr != null)
        {
            return;
        }

        Expr? argument = null;
        foreach (var fn in spec.Functions)
        {
            if (fn.ArgCount == 0)
                continue;
            if (fn.ArgCount != 1 || fn.ArgOffset != 0)
                return;

            Expr aggregate = fn.ResultColumnIndex < resultExprs.Count
                ? resultExprs[fn.ResultColumnIndex].Expression!
                : hiddenWrappedAggs[fn.ResultColumnIndex - resultExprs.Count].aggExpr;
            if (aggregate.Args is not { Count: > 0 } || aggregate.Args[0].Kind != ExprKind.Column)
                return;
            argument ??= aggregate.Args[0];
        }

        if (argument == null)
            return;
        var (argumentCursor, argumentColumn, argumentInfo) = ctx.ResolveColumnFull(
            argument.TableName, argument.Name ?? "");
        if (argumentCursor != keyCursor || argumentInfo == null ||
            argumentInfo.IsGenerated || argumentInfo.DefaultExpr != null)
        {
            return;
        }

        spec.DirectCursor = keyCursor;
        spec.DirectKeyColumn = keyColumn;
        spec.DirectArgumentColumn = argumentColumn;
    }

    private static bool TryEmitFastRowidJoinGroupedAggregate(
        Select sel,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        QueryPlan? outerRowidPlan,
        int outerRowidKeyReg,
        int outerRowidUpperReg,
        bool noMatchedJoinRegs,
        Expr?[] rowidProbeExpr,
        IndexJoinProbe?[] indexProbe,
        bool hasAggOrderBy,
        TableInfo? outerTableInfo,
        TableInfo?[] innerTableInfo,
        Expr? lateWhere,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int nonAggInfoCount,
        ref int cursorCount)
    {
        if (cursorMap.Count != 2 ||
            outerRowidPlan == null ||
            !noMatchedJoinRegs ||
            rowidProbeExpr[1] == null ||
            indexProbe[1] != null ||
            hasAggOrderBy ||
            sel.OrderBy != null ||
            !TryGetFastRowidJoinGroupLabelCountSumColumns(
                resultExprs,
                sel.GroupBy,
                rowidProbeExpr[1],
                cursorMap[0].cursor,
                outerTableInfo,
                cursorMap[1].cursor,
                innerTableInfo[1],
                lateWhere,
                sel.Having,
                aggInfoList,
                nonAggInfoCount,
                ctx,
                out int fastGroupJoinColumn,
                out int fastGroupSumColumn,
                out int fastGroupLabelColumn))
        {
            return false;
        }

        int lowerReg = -1;
        int lowerStrict = 0;
        int upperReg = -1;
        int upperMode = 0;

        if (outerRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
        {
            ExprCompiler.Compile(outerRowidPlan.EqualityTerm!.Value.ValueExpr, outerRowidKeyReg, ctx);
            lowerReg = outerRowidKeyReg;
            upperReg = outerRowidKeyReg;
            upperMode = 2;
        }
        else
        {
            if (outerRowidPlan.LowerBound != null)
            {
                ExprCompiler.Compile(outerRowidPlan.LowerBound.Value.ValueExpr, outerRowidKeyReg, ctx);
                lowerReg = outerRowidKeyReg;
                lowerStrict = outerRowidPlan.LowerOp == ">" ? 1 : 0;
            }

            if (outerRowidPlan.UpperBound != null)
            {
                ExprCompiler.Compile(outerRowidPlan.UpperBound.Value.ValueExpr, outerRowidUpperReg, ctx);
                upperReg = outerRowidUpperReg;
                upperMode = outerRowidPlan.UpperOp == "<=" ? 2 : 1;
            }
        }

        int fastGroupStateId = cursorCount++;
        int useSmallInnerRowidSet = ShouldUseRowidPayloadCache(innerTableInfo[1]) ? 1 : 0;
        b.AddOp4(Opcode.RowidJoinGroupLabelCountSum, cursorMap[0].cursor, cursorMap[1].cursor, fastGroupStateId,
            new P4Union
            {
                Ai = new[]
                {
                    -1,
                    fastGroupLabelColumn,
                    fastGroupJoinColumn,
                    fastGroupSumColumn,
                    lowerReg,
                    lowerStrict,
                    upperReg,
                    upperMode,
                    useSmallInnerRowidSet
                }
            },
            P4Type.IntArray);

        int fastEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.RowidJoinGroupRewind, fastGroupStateId, fastEndLabel);
        int fastLoopTop = b.Vdbe.NOp;
        b.AddOp2(Opcode.RowidJoinGroupLoad, fastGroupStateId, resultBase);
        b.AddOp2(Opcode.ResultRow, resultBase, nCols);
        b.AddOp2(Opcode.RowidJoinGroupNext, fastGroupStateId, fastLoopTop);
        b.ResolveLabel(fastEndLabel);
        EmitPhysicalResultMetadata(resultExprs, nCols, -1, 0, b);
        return true;
    }

    private static GroupAggSpec BuildGroupAggSpec(
        int stateId,
        int nGroupBy,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)>? hiddenWrappedAggs = null)
    {
        var argSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int nextArgSlot = 0;
        int hiddenCount = hiddenWrappedAggs?.Count ?? 0;
        var funcs = new GroupAggFuncSpec[aggInfoList.Count + hiddenCount];

        for (int i = 0; i < aggInfoList.Count; i++)
        {
            var ai = aggInfoList[i];
            int actualNA = ai.star ? 0 : ai.na;
            int argOffset = 0;
            if (actualNA == 1)
            {
                string argKey = StatementSerializer.ExprToSql(resultExprs[ai.ci].Expression!.Args![0]);
                if (!argSlots.TryGetValue(argKey, out argOffset))
                {
                    argOffset = nextArgSlot++;
                    argSlots[argKey] = argOffset;
                }
            }
            else if (actualNA > 1)
            {
                argOffset = nextArgSlot;
                nextArgSlot += actualNA;
            }

            funcs[i] = new GroupAggFuncSpec
            {
                FunctionName = ai.fn,
                ArgCount = actualNA,
                ArgOffset = argOffset,
                ResultColumnIndex = ai.ci
            };
        }

        for (int i = 0; i < hiddenCount; i++)
        {
            var hidden = hiddenWrappedAggs![i];
            int actualNA = hidden.star ? 0 : hidden.nArgs;
            int argOffset = 0;
            if (actualNA == 1)
            {
                string argKey = StatementSerializer.ExprToSql(hidden.aggExpr.Args![0]);
                if (!argSlots.TryGetValue(argKey, out argOffset))
                {
                    argOffset = nextArgSlot++;
                    argSlots[argKey] = argOffset;
                }
            }
            else if (actualNA > 1)
            {
                argOffset = nextArgSlot;
                nextArgSlot += actualNA;
            }

            funcs[aggInfoList.Count + i] = new GroupAggFuncSpec
            {
                FunctionName = hidden.fn,
                ArgCount = actualNA,
                ArgOffset = argOffset,
                ResultColumnIndex = resultExprs.Count + i
            };

            if (actualNA == 1 &&
                string.Equals(hidden.fn, "avg", StringComparison.OrdinalIgnoreCase))
            {
                for (int functionIndex = 0; functionIndex < aggInfoList.Count; functionIndex++)
                {
                    if (funcs[functionIndex].ArgOffset == argOffset &&
                        funcs[functionIndex].ArgCount == 1 &&
                        string.Equals(funcs[functionIndex].FunctionName, "sum",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        funcs[aggInfoList.Count + i].DerivedFromFunctionIndex = functionIndex;
                        break;
                    }
                }
            }
        }

        return new GroupAggSpec
        {
            StateId = stateId,
            KeyCount = nGroupBy,
            ArgSlotCount = nextArgSlot,
            Functions = funcs,
            GroupKeyResultColumns = groupKeyResultColumns,
            FastShape = DetectGroupAggFastShape(funcs)
        };
    }

    private static GroupAggFastShape DetectGroupAggFastShape(GroupAggFuncSpec[] functions)
    {
        if (functions.Length == 3 &&
            IsGroupAggFunction(functions[0], "count", 0) &&
            IsGroupAggFunction(functions[1], "sum", 1) &&
            IsGroupAggFunction(functions[2], "avg", 1) &&
            functions[2].ArgOffset == functions[1].ArgOffset &&
            functions[2].DerivedFromFunctionIndex == 1)
            return GroupAggFastShape.CountSumDerivedAvg;

        if (functions.Length == 5 &&
            IsGroupAggFunction(functions[0], "count", 0) &&
            IsGroupAggFunction(functions[1], "avg", 1) &&
            IsGroupAggFunction(functions[2], "min", 1) &&
            IsGroupAggFunction(functions[3], "max", 1) &&
            IsGroupAggFunction(functions[4], "sum", 1) &&
            functions[1].ArgOffset == functions[2].ArgOffset &&
            functions[1].ArgOffset == functions[3].ArgOffset &&
            functions[1].ArgOffset == functions[4].ArgOffset)
            return GroupAggFastShape.CountAvgMinMaxSum;

        return GroupAggFastShape.None;
    }

    private static bool IsGroupAggFunction(
        GroupAggFuncSpec function, string name, int argumentCount)
        => function.ArgCount == argumentCount &&
           string.Equals(function.FunctionName, name, StringComparison.OrdinalIgnoreCase);
}
