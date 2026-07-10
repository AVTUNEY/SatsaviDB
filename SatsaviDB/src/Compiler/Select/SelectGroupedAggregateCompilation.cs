using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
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

    private sealed class GroupedSorterDrainContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public int GroupSorterCur;
        public int NGroupBy;
        public int TotalDataCols;
        public int TotalAggSlots;
        public int TotalStoredNonAggSlots;
        public int HiddenWrappedArgSlots;
        public int ResultBase;
        public int NCols;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public List<(int ci, int slot)> GroupedStoredNonAggInfoList = [];
        public Dictionary<int, int> GroupedNonAggGroupKeyMap = [];
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public Dictionary<string, int> HiddenWrappedAggKeyMap = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<int> WrappedAggColSet = [];
        public Dictionary<int, int> FilterSlotMap = [];
        public int AggOutSorterCur;
        public int NAggOrderBy;
        public int AggOutSortBase;
        public int AggLimitReg;
        public int AggOffsetReg;
        public int GroupEndLabel;
        public int PrevKeyBase;
        public int CurKeyBase;
        public int FirstRowFlagReg;
        public int DataRegBase;
        public Dictionary<string, int> HavingMap = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<Expr, int> HavingExprMap = [];
        public List<(string fn, int hidReg)> HiddenHavingAggs = [];
    }

    private sealed class GroupedAggregateOuterAccess
    {
        public Expr? EarlyWhere;
        public Expr? LateWhere;
        public QueryPlan? IndexPlan;
        public int IndexCursor = -1;
        public int IndexKeyReg = -1;
        public int IndexKeyCols;
        public int IndexRowidReg = -1;
        public int InValueCursor = -1;
        public int InValueAdvanceLabel = -1;
        public int InValueLoopTop = -1;
        public IndexInfo? IndexInfo;
        public TableInfo? TableInfo;
        public bool IndexCoversJoinBody;
        public QueryPlan? RowidPlan;
        public int RowidKeyReg = -1;
        public int RowidUpperReg = -1;
        public Dictionary<(int Cursor, int Column), int>? CoveredColumnRegs;
    }

    private sealed class LegacyAggregateJoinTailContext
    {
        public Select Sel = null!;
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
        public bool HasOuterIndexPlan;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
        public bool IsOuterKeyStreamingGroupBy;
        public Expr? LateWhere;
        public Dictionary<(int Cursor, int Column), int>? AggregateJoinColumnRegs;
        public bool UseJoinHashAgg;
        public int NGroupBy;
        public int GroupKeyBase;
        public int GroupArgBase;
        public int GroupAggStateId;
        public GroupAggSpec? GroupAggSpec;
        public int GroupSortBase;
        public int GroupSorterCursor;
        public int TotalSorterCols;
        public int TotalDataCols;
        public int TotalAggSlots;
        public int TotalStoredNonAggSlots;
        public int HiddenWrappedArgSlots;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public List<(int ci, int slot)> GroupedStoredNonAggInfoList = [];
        public int[] GroupKeyResultColumns = [];
        public Dictionary<int, int> GroupedNonAggGroupKeyMap = [];
        public Dictionary<string, int> HiddenWrappedAggKeyMap = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<int> WrappedAggColSet = [];
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public Dictionary<int, int> FilterSlotMap = [];
        public int ResultBase;
        public int NCols;
        public int AggOutSorterCur;
        public int NAggOrderBy;
        public int AggOutSortBase;
        public int AggLimitReg;
        public int AggOffsetReg;
    }

    private sealed class GroupedAggregateJoinStartupContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<(int cursor, int endLabel)> CursorMap = [];
        public GroupedAggregateOuterAccess OuterAccess = null!;
        public List<int> LoopTops = [];
        public int SkipLabel;
        public Expr? EarlyWhere;
        public bool IsOuterKeyStreamingGroupBy;
        public int ResultBase;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] MatchedRegs = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public (Expr InnerKey, Expr OuterKey)?[] HashJoinKey = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinNoMatchLabel = [];
        public Dictionary<int, (string funcName, List<Expr> args, int argReg)> TvfJoinInfo = [];
    }

    private sealed class GroupedAggregateRowQualificationContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public int SkipLabel;
        public Expr? LateWhere;
        public Expr?[] JoinOnConds = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] MatchedRegs = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public bool[] IndexProbeRowidOnly = [];
        public IndexInfo?[] InnerIndexInfo = [];
        public TableInfo?[] InnerTableInfo = [];
        public bool[] InnerIndexCoversJoinBody = [];
        public (Expr InnerKey, Expr OuterKey)?[] HashJoinKey = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinMatchTop = [];
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public Dictionary<(int Cursor, int Column), int>? ColumnRegs;
    }

    private sealed class GroupedAggregateRowEmissionContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public bool IsOuterKeyStreamingGroupBy;
        public bool UseJoinHashAgg;
        public int ResultBase;
        public int NGroupBy;
        public int GroupKeyBase;
        public int GroupArgBase;
        public int GroupAggStateId;
        public GroupAggSpec? GroupAggSpec;
        public int GroupSortBase;
        public int GroupSorterCursor;
        public int TotalSorterCols;
        public int TotalAggSlots;
        public int TotalStoredNonAggSlots;
        public int HiddenWrappedArgSlots;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> GroupedStoredNonAggInfoList = [];
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public Dictionary<int, int> FilterSlotMap = [];
        public bool[] IndexProbeRowidOnly = [];
        public int[] IdxProbeCursor = [];
        public Dictionary<(int Cursor, int Column), int>? ColumnRegs;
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
                if (inSelectKeys.Contains(key))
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
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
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

            var args = resultExprs[fn.ResultColumnIndex].Expression!.Args!;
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
        int aggOutSorterCur,
        int nAggOrderBy,
        int aggOutSortBase,
        int aggLimitReg,
        int aggOffsetReg,
        ref int cursorCount)
    {
        int groupAggStateId = cursorCount++;
        var groupAggSpec = BuildGroupAggSpec(groupAggStateId, nGroupBy, resultExprs,
            aggInfoList, groupKeyResultColumns);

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
            groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec);
        b.ResolveLabel(hashSkipLabel);

        b.AddOp2(Opcode.Next, cursorMap[0].cursor, hashLoopTop);
        b.ResolveLabel(cursorMap[0].endLabel);

        var hashHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hashHavingExprMap = new Dictionary<Expr, int>();
        BuildGroupedHavingResultMaps(sel, resultExprs, aggInfoList, groupKeyResultColumns,
            resultBase, hashHavingMap, hashHavingExprMap);

        EmitGroupAggResults(sel, resultBase, nCols, groupAggStateId, ctx, b, groupAggSpec,
            hashHavingMap, aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy,
            aggLimitReg, aggOffsetReg, hashHavingExprMap);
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
        EmitLegacyResultMetadata(resultExprs, nCols, -1, 0, b);
        return true;
    }

    private static GroupedAggregateOuterAccess PlanGroupedAggregateOuterAccess(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap,
        bool noMatchedJoinRegs,
        Expr? earlyWhere,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<ResultColumn> resultExprs,
        ref int cursorCount)
    {
        var access = new GroupedAggregateOuterAccess
        {
            EarlyWhere = earlyWhere,
            LateWhere = lateWhere
        };

        if (cursorMap.Count == 0)
            return access;

        access.TableInfo = FindTableForCursor(ctx, cursorMap[0].cursor);

        if (cursorMap.Count > 1 &&
            noMatchedJoinRegs &&
            TryPlanOuterIndexScan(access.EarlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterIndexScan))
        {
            access.IndexPlan = plannedOuterIndexScan;
            access.EarlyWhere = RemovePlannedAccessTerms(access.EarlyWhere, access.IndexPlan);
            access.IndexInfo = schema.FindIndex(access.IndexPlan.IndexName!);
            access.TableInfo = FindTableForCursor(ctx, cursorMap[0].cursor);

            if (access.IndexInfo != null && access.TableInfo != null)
            {
                access.IndexCoversJoinBody = CanUseCoveredAggregateJoinScan(
                    access.IndexInfo,
                    access.TableInfo,
                    cursorMap[0].cursor,
                    access.EarlyWhere,
                    access.LateWhere,
                    joinOnConds,
                    sel.OrderBy,
                    resultExprs,
                    sel,
                    ctx);
            }

            access.IndexCursor = cursorCount++;
            b.AllocCursor(access.IndexCursor + 1);
            b.AddOp4Str(Opcode.OpenIndex, access.IndexCursor, 0, 0, access.IndexPlan.IndexName!);

            int prefixKeyCols = access.IndexPlan.IndexPrefixTerms?.Count ?? 0;
            access.IndexKeyCols = access.IndexPlan.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
                ? prefixKeyCols
                : prefixKeyCols + 1;
            access.IndexKeyReg = ctx.AllocTemp(Math.Max(access.IndexKeyCols, 1));
            access.IndexRowidReg = ctx.AllocTemp();

            if (access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
            {
                access.InValueCursor = cursorCount++;
                b.AllocCursor(access.InValueCursor + 1);
                b.AddOp2(Opcode.OpenEphemeral, access.InValueCursor, 0);

                int valueRowidReg = ctx.AllocTemp();
                int valueRecordReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, valueRowidReg);
                foreach (var valueExpr in access.IndexPlan.InValues!)
                {
                    ExprCompiler.Compile(valueExpr, access.IndexKeyReg, ctx);
                    b.AddOp3(Opcode.MakeRecord, access.IndexKeyReg, 1, valueRecordReg);
                    b.AddOp2(Opcode.AddImm, valueRowidReg, 1);
                    b.AddOp3(Opcode.Insert, access.InValueCursor, valueRecordReg, valueRowidReg);
                }
            }
        }
        else if (cursorMap.Count > 1 &&
            noMatchedJoinRegs &&
            TryPlanOuterRowidScan(access.EarlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScan))
        {
            access.RowidPlan = plannedOuterRowidScan;
            access.EarlyWhere = RemovePlannedAccessTerms(access.EarlyWhere, access.RowidPlan);
            access.LateWhere = RemovePlannedAccessTerms(access.LateWhere, access.RowidPlan);
            access.RowidKeyReg = ctx.AllocTemp();
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidRange && access.RowidPlan.UpperBound != null)
                access.RowidUpperReg = ctx.AllocTemp();
        }

        return access;
    }

    private static void EmitGroupedAggregateOuterAccessStart(
        GroupedAggregateOuterAccess access,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (access.IndexPlan != null)
        {
            int prefixKeyCols = access.IndexPlan.IndexPrefixTerms?.Count ?? 0;
            if (access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
            {
                access.InValueAdvanceLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, access.InValueCursor, cursorMap[0].endLabel);
                access.InValueLoopTop = b.Vdbe.NOp;
                b.AddOp3(Opcode.Column, access.InValueCursor, 0, access.IndexKeyReg);
                b.AddOp4Int(Opcode.SeekGE, access.IndexCursor, access.InValueAdvanceLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (access.IndexPlan.Type == QueryPlan.PlanType.IndexEquality)
            {
                if (prefixKeyCols > 0)
                    CompileIndexPrefix(access.IndexPlan, access.IndexKeyReg, ctx);
                else
                    ExprCompiler.Compile(access.IndexPlan.EqualityTerm!.Value.ValueExpr, access.IndexKeyReg, ctx);
                b.AddOp4Int(Opcode.SeekGE, access.IndexCursor, cursorMap[0].endLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (access.IndexPlan.Type == QueryPlan.PlanType.IndexIsNull)
            {
                b.AddOp2(Opcode.Null, 0, access.IndexKeyReg);
                b.AddOp2(Opcode.Rewind, access.IndexCursor, cursorMap[0].endLabel);
            }
            else if (access.IndexPlan.LowerBound != null)
            {
                CompileIndexPrefix(access.IndexPlan, access.IndexKeyReg, ctx);
                ExprCompiler.Compile(access.IndexPlan.LowerBound.Value.ValueExpr, access.IndexKeyReg + prefixKeyCols, ctx);
                var seekOp = access.IndexPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                b.AddOp4Int(seekOp, access.IndexCursor, cursorMap[0].endLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (prefixKeyCols > 0)
            {
                CompileIndexPrefix(access.IndexPlan, access.IndexKeyReg, ctx);
                b.AddOp4Int(Opcode.SeekGE, access.IndexCursor, cursorMap[0].endLabel, access.IndexKeyReg, prefixKeyCols);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, access.IndexCursor, cursorMap[0].endLabel);
            }

            return;
        }

        if (access.RowidPlan != null)
        {
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                ExprCompiler.Compile(access.RowidPlan.EqualityTerm!.Value.ValueExpr, access.RowidKeyReg, ctx);
                b.AddOp2(Opcode.IsNull, access.RowidKeyReg, cursorMap[0].endLabel);
                b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, access.RowidKeyReg, 1);
            }
            else
            {
                if (access.RowidPlan.LowerBound != null)
                {
                    ExprCompiler.Compile(access.RowidPlan.LowerBound.Value.ValueExpr, access.RowidKeyReg, ctx);
                    b.AddOp2(Opcode.IsNull, access.RowidKeyReg, cursorMap[0].endLabel);
                    var seekOp = access.RowidPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                    b.AddOp4Int(seekOp, cursorMap[0].cursor, cursorMap[0].endLabel, access.RowidKeyReg, 1);
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                }

                if (access.RowidPlan.UpperBound != null)
                {
                    ExprCompiler.Compile(access.RowidPlan.UpperBound.Value.ValueExpr, access.RowidUpperReg, ctx);
                    b.AddOp2(Opcode.IsNull, access.RowidUpperReg, cursorMap[0].endLabel);
                }
            }

            return;
        }

        b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
    }

    private static void EmitGroupedAggregateOuterAccessCurrentRow(
        GroupedAggregateOuterAccess access,
        List<(int cursor, int endLabel)> cursorMap,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (access.IndexPlan != null)
        {
            int prefixKeyCols = access.IndexPlan.IndexPrefixTerms?.Count ?? 0;
            if (access.IndexPlan.Type == QueryPlan.PlanType.IndexEquality ||
                access.IndexPlan.Type == QueryPlan.PlanType.IndexIsNull ||
                access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
            {
                int exitLabel = access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint
                    ? access.InValueAdvanceLabel
                    : cursorMap[0].endLabel;
                b.AddOp4Int(Opcode.IdxGT, access.IndexCursor, exitLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (access.IndexPlan.UpperBound != null)
            {
                int upperKeyReg = ctx.AllocTemp(access.IndexKeyCols);
                CompileIndexPrefix(access.IndexPlan, upperKeyReg, ctx);
                ExprCompiler.Compile(access.IndexPlan.UpperBound.Value.ValueExpr, upperKeyReg + prefixKeyCols, ctx);
                var stopOp = access.IndexPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                b.AddOp4Int(stopOp, access.IndexCursor, cursorMap[0].endLabel, upperKeyReg, access.IndexKeyCols);
            }
            else if (prefixKeyCols > 0)
            {
                int prefixStopKeyReg = ctx.AllocTemp(prefixKeyCols);
                CompileIndexPrefix(access.IndexPlan, prefixStopKeyReg, ctx);
                b.AddOp4Int(Opcode.IdxGT, access.IndexCursor, cursorMap[0].endLabel, prefixStopKeyReg, prefixKeyCols);
            }

            b.AddOp2(Opcode.IdxRowid, access.IndexCursor, access.IndexRowidReg);
            if (access.IndexCoversJoinBody && access.IndexInfo != null && access.TableInfo != null)
            {
                access.CoveredColumnRegs = EmitCoveredIndexColumnCache(
                    access.IndexInfo,
                    access.TableInfo,
                    cursorMap[0].cursor,
                    access.IndexCursor,
                    access.IndexRowidReg,
                    ctx,
                    b);
            }
            else
            {
                b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, skipLabel, access.IndexRowidReg);
            }

            return;
        }

        if (access.RowidPlan != null)
        {
            int currentOuterRowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidReg);
            access.CoveredColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(1);
            SeedRowidColumnCache(access.CoveredColumnRegs, access.TableInfo, cursorMap[0].cursor, currentOuterRowidReg);
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                b.AddOp3(Opcode.Gt, currentOuterRowidReg, cursorMap[0].endLabel, access.RowidKeyReg);
            }
            else if (access.RowidPlan.UpperBound != null)
            {
                var stopOp = access.RowidPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                b.AddOp3(stopOp, currentOuterRowidReg, cursorMap[0].endLabel, access.RowidUpperReg);
            }
        }
    }

    private static Dictionary<(int Cursor, int Column), int>? EmitGroupedAggregateJoinStartup(
        GroupedAggregateJoinStartupContext startup,
        ref int cursorCount)
    {
        var b = startup.Builder;
        var ctx = startup.CompileCtx;
        var cursorMap = startup.CursorMap;

        if (cursorMap.Count == 0)
            return startup.OuterAccess.CoveredColumnRegs;

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (startup.IndexProbe[i] != null)
            {
                startup.IdxProbeCursor[i] = cursorCount++;
                b.AllocCursor(startup.IdxProbeCursor[i] + 1);
                b.AddOp4Str(Opcode.OpenIndex, startup.IdxProbeCursor[i], 0, 0,
                    startup.IndexProbe[i]!.Value.IndexName);
                startup.IdxProbeKeyCols[i] = Math.Max(1, startup.IndexProbe[i]!.Value.KeyColumnCount);
                startup.IdxProbeKeyReg[i] = ctx.AllocTemp(startup.IdxProbeKeyCols[i]);
            }
        }

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (startup.HashJoinKey[i] == null) continue;
            if (startup.IndexProbe[i] != null || startup.RowidProbeExpr[i] != null) continue;

            var spec = new HashJoinSpec(cursorMap[i].cursor, 0, 0, startup.HashJoinHtId[i]);
            b.AddOp4(Opcode.BuildHashTable, 0, 0, 0, new P4Union { P = spec }, P4Type.HashTableSpec);
            int endBuildLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, endBuildLabel);
            int buildTop = b.Vdbe.NOp;
            int innerKeyReg = ctx.AllocTemp();
            ExprCompiler.Compile(startup.HashJoinKey[i]!.Value.InnerKey, innerKeyReg, ctx);
            b.AddOp3(Opcode.AddRowToHashTable, startup.HashJoinHtId[i], cursorMap[i].cursor, innerKeyReg);
            b.AddOp2(Opcode.Next, cursorMap[i].cursor, buildTop);
            b.ResolveLabel(endBuildLabel);
        }

        EmitGroupedAggregateOuterAccessStart(startup.OuterAccess, cursorMap, ctx, b);
        startup.LoopTops.Add(b.Vdbe.NOp);
        EmitGroupedAggregateOuterAccessCurrentRow(startup.OuterAccess, cursorMap, startup.SkipLabel, ctx, b);
        var outerCoveredColumnRegs = startup.OuterAccess.CoveredColumnRegs;

        if (startup.IsOuterKeyStreamingGroupBy)
        {
            foreach (var (ci, _, _, _, _) in startup.AggInfoList)
                b.AddOp2(Opcode.Null, 0, startup.ResultBase + ci);
        }

        if (startup.EarlyWhere != null)
        {
            int earlyCondReg = ctx.AllocTemp();
            if (outerCoveredColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(startup.EarlyWhere, earlyCondReg, ctx, outerCoveredColumnRegs);
            else
                ExprCompiler.Compile(startup.EarlyWhere, earlyCondReg, ctx);
            b.AddOp2(Opcode.IfNot, earlyCondReg, startup.SkipLabel);
        }

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (startup.MatchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 0, startup.MatchedRegs[i]);

            if (startup.TvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvf))
            {
                for (int ai = 0; ai < tvf.args.Count; ai++)
                    ExprCompiler.Compile(tvf.args[ai], tvf.argReg + ai, ctx);
                if (tvf.args.Count == 0)
                    b.AddOp2(Opcode.Null, 0, tvf.argReg);
                b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvf.argReg, tvf.args.Count, tvf.funcName);
            }

            if (startup.RowidProbeExpr[i] != null)
            {
                startup.LoopTops.Add(-1);
            }
            else if (startup.IndexProbe[i] != null)
            {
                CompileIndexProbeKey(startup.IndexProbe[i]!.Value, startup.IdxProbeKeyReg[i], ctx,
                    outerCoveredColumnRegs);
                if (startup.MatchedRegs[i] >= 0)
                {
                    for (int keyCol = 0; keyCol < startup.IdxProbeKeyCols[i]; keyCol++)
                        b.AddOp2(Opcode.IsNull, startup.IdxProbeKeyReg[i] + keyCol, cursorMap[i].endLabel);
                }

                b.AddOp4Int(Opcode.SeekGE, startup.IdxProbeCursor[i], cursorMap[i].endLabel,
                    startup.IdxProbeKeyReg[i], startup.IdxProbeKeyCols[i]);
                startup.LoopTops.Add(b.Vdbe.NOp);
            }
            else if (startup.HashJoinKey[i] != null)
            {
                startup.HashJoinMatchReg[i] = ctx.AllocTemp();
                int probeKeyReg = ctx.AllocTemp();
                if (outerCoveredColumnRegs != null)
                    ExprCompiler.CompileWithColumnCache(startup.HashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx,
                        outerCoveredColumnRegs);
                else
                    ExprCompiler.Compile(startup.HashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx);
                b.AddOp3(Opcode.ProbeHashTable, startup.HashJoinHtId[i], probeKeyReg, startup.HashJoinMatchReg[i]);
                if (startup.MatchedRegs[i] >= 0)
                {
                    startup.HashJoinNoMatchLabel[i] = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, startup.HashJoinMatchReg[i], startup.HashJoinNoMatchLabel[i]);
                }
                else
                {
                    b.AddOp2(Opcode.IfNot, startup.HashJoinMatchReg[i], cursorMap[i].endLabel);
                }

                startup.LoopTops.Add(-2);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                startup.LoopTops.Add(b.Vdbe.NOp);
            }
        }

        return outerCoveredColumnRegs;
    }

    private static Dictionary<(int Cursor, int Column), int>? EmitGroupedAggregateRowQualification(
        GroupedAggregateRowQualificationContext qualification)
    {
        var sel = qualification.Sel;
        var b = qualification.Builder;
        var ctx = qualification.CompileCtx;
        var resultExprs = qualification.ResultExprs;
        var cursorMap = qualification.CursorMap;
        var columnRegs = qualification.ColumnRegs;

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (qualification.JoinOnConds[i] == null)
            {
                if (qualification.MatchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
                continue;
            }

            if (qualification.RowidProbeExpr[i] != null)
            {
                int rowidReg = ctx.AllocTemp();
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(qualification.RowidProbeExpr[i]!, rowidReg, ctx, columnRegs);
                else
                    ExprCompiler.Compile(qualification.RowidProbeExpr[i]!, rowidReg, ctx);

                b.AddOp2(Opcode.MustBeInt, rowidReg, qualification.SkipLabel);
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, qualification.SkipLabel, rowidReg);
                if (InnerCursorUnusedAfterPlanning(qualification.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                        resultExprs, qualification.AggInfoList, qualification.NonAggInfoList, cursorMap[i].cursor, ctx))
                    b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
                else
                    b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(qualification.InnerTableInfo[i]);
                continue;
            }

            if (qualification.IndexProbe[i] != null)
            {
                b.AddOp4Int(Opcode.IdxGT, qualification.IdxProbeCursor[i], cursorMap[i].endLabel,
                    qualification.IdxProbeKeyReg[i], qualification.IdxProbeKeyCols[i]);

                if (qualification.InnerIndexCoversJoinBody[i] &&
                    qualification.InnerIndexInfo[i] != null &&
                    qualification.InnerTableInfo[i] != null)
                {
                    var requiredInnerColumns = CollectReferencedTableColumnsForCache(
                        qualification.InnerTableInfo[i]!,
                        cursorMap[i].cursor,
                        ctx,
                        IndexProbeCacheExpressions(resultExprs, sel.OrderBy, qualification.LateWhere,
                            qualification.IndexProbe[i]!.Value.Residual, sel.Having, qualification.JoinOnConds, i,
                            sel.GroupBy));

                    int rowidReg = -1;
                    if (CoveredCacheNeedsRowid(qualification.InnerTableInfo[i]!, requiredInnerColumns))
                    {
                        rowidReg = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, qualification.IdxProbeCursor[i], rowidReg);
                    }

                    var innerCoveredRegs = EmitCoveredIndexColumnCache(
                        qualification.InnerIndexInfo[i]!,
                        qualification.InnerTableInfo[i]!,
                        cursorMap[i].cursor,
                        qualification.IdxProbeCursor[i],
                        rowidReg,
                        ctx,
                        b,
                        requiredInnerColumns);

                    if (columnRegs == null)
                        columnRegs = innerCoveredRegs;
                    else
                        foreach (var kv in innerCoveredRegs)
                            columnRegs[kv.Key] = kv.Value;
                }
                else if (!qualification.IndexProbeRowidOnly[i])
                {
                    int rowidReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.IdxRowid, qualification.IdxProbeCursor[i], rowidReg);
                    int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, qualification.SkipLabel, rowidReg);
                    b.Vdbe.AOp[notExistsOp].P5 =
                        RowidPayloadCacheMode(qualification.InnerTableInfo[i], qualification.InnerIndexInfo[i]);

                    if (qualification.InnerIndexInfo[i] != null && qualification.InnerTableInfo[i] != null)
                    {
                        var requiredInnerColumns = CollectReferencedTableColumnsForCache(
                            qualification.InnerTableInfo[i]!,
                            cursorMap[i].cursor,
                            ctx,
                            IndexProbeCacheExpressions(resultExprs, sel.OrderBy, qualification.LateWhere,
                                qualification.IndexProbe[i]!.Value.Residual, sel.Having, qualification.JoinOnConds, i,
                                sel.GroupBy));

                        var partialInnerRegs = EmitCoveredIndexColumnCache(
                            qualification.InnerIndexInfo[i]!,
                            qualification.InnerTableInfo[i]!,
                            cursorMap[i].cursor,
                            qualification.IdxProbeCursor[i],
                            rowidReg,
                            ctx,
                            b,
                            requiredInnerColumns);

                        if (partialInnerRegs.Count > 0)
                        {
                            if (columnRegs == null)
                                columnRegs = partialInnerRegs;
                            else
                                foreach (var kv in partialInnerRegs)
                                    columnRegs[kv.Key] = kv.Value;
                        }
                    }
                }

                if (qualification.IndexProbe[i]!.Value.Residual != null)
                {
                    int residualReg = ctx.AllocTemp();
                    if (columnRegs != null)
                        ExprCompiler.CompileWithColumnCache(qualification.IndexProbe[i]!.Value.Residual!, residualReg,
                            ctx, columnRegs);
                    else
                        ExprCompiler.Compile(qualification.IndexProbe[i]!.Value.Residual!, residualReg, ctx);
                    b.AddOp2(Opcode.IfNot, residualReg, qualification.SkipLabel);
                }

                if (qualification.MatchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
                continue;
            }

            if (qualification.HashJoinKey[i] != null)
            {
                qualification.HashJoinMatchTop[i] = b.Vdbe.NOp;
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, qualification.SkipLabel,
                    qualification.HashJoinMatchReg[i]);
                b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(qualification.InnerTableInfo[i]);

                if (qualification.JoinOnConds[i] != null)
                {
                    int condReg = ctx.AllocTemp();
                    if (columnRegs != null)
                        ExprCompiler.CompileWithColumnCache(qualification.JoinOnConds[i]!, condReg, ctx, columnRegs);
                    else
                        ExprCompiler.Compile(qualification.JoinOnConds[i]!, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, qualification.SkipLabel);
                }

                if (qualification.MatchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
                continue;
            }

            int joinCondReg = ctx.AllocTemp();
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(qualification.JoinOnConds[i]!, joinCondReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(qualification.JoinOnConds[i]!, joinCondReg, ctx);
            b.AddOp2(Opcode.IfNot, joinCondReg, qualification.SkipLabel);
            if (qualification.MatchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
        }

        if (qualification.LateWhere != null)
        {
            int whereReg = ctx.AllocTemp();
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(qualification.LateWhere, whereReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(qualification.LateWhere, whereReg, ctx);
            b.AddOp2(Opcode.IfNot, whereReg, qualification.SkipLabel);
        }

        return columnRegs;
    }

    private static void EmitGroupedAggregateRow(GroupedAggregateRowEmissionContext emission)
    {
        var sel = emission.Sel;
        var b = emission.Builder;
        var ctx = emission.CompileCtx;
        var resultExprs = emission.ResultExprs;

        if (emission.IsOuterKeyStreamingGroupBy)
        {
            foreach (var (ci, fn, na, star, _) in emission.AggInfoList)
            {
                int actualArgCount = star ? 0 : na;
                if (actualArgCount > 0)
                {
                    int argReg = ctx.AllocTemp(actualArgCount);
                    for (int j = 0; j < actualArgCount; j++)
                    {
                        var argExpr = resultExprs[ci].Expression!.Args![j];
                        if (emission.IndexProbeRowidOnly[1] &&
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

    private static void EmitLegacyAggregateOuterNullRow(
        LegacyAggregateJoinTailContext tail,
        int cursor,
        int matchedReg,
        int? noMatchLabel = null)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        int afterNull = b.MakeLabel();
        b.AddOp2(Opcode.If, matchedReg, afterNull);
        if (noMatchLabel.HasValue)
            b.ResolveLabel(noMatchLabel.Value);

        b.AddOp2(Opcode.NullRow, cursor, 0);
        if (tail.LateWhere != null)
        {
            int nullCondReg = ctx.AllocTemp();
            ExprCompiler.Compile(tail.LateWhere, nullCondReg, ctx);
            b.AddOp2(Opcode.IfNot, nullCondReg, afterNull);
        }

        if (tail.UseJoinHashAgg)
        {
            EmitGroupAggStep(tail.Sel, b, ctx, tail.ResultExprs, tail.NGroupBy,
                tail.GroupKeyBase, tail.GroupArgBase, tail.GroupAggStateId, tail.GroupAggSpec!);
        }
        else
        {
            EmitGroupedSorterInsertRow(
                tail.Sel,
                b,
                ctx,
                tail.ResultExprs,
                tail.NGroupBy,
                tail.GroupSortBase,
                tail.GroupSorterCursor,
                tail.TotalSorterCols,
                tail.TotalAggSlots,
                tail.TotalStoredNonAggSlots,
                tail.HiddenWrappedArgSlots,
                tail.AggInfoList,
                tail.GroupedStoredNonAggInfoList,
                tail.HiddenWrappedAggs,
                tail.FilterSlotMap);
        }

        b.ResolveLabel(afterNull);
    }

    private static void EmitLegacyOuterKeyStreamingAggregateResult(
        LegacyAggregateJoinTailContext tail,
        int endLabel)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var havingExprMap = new Dictionary<Expr, int>();
        foreach (var (ci, _, _, _, _) in tail.AggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, tail.ResultExprs[ci].Expression, tail.ResultBase + ci);
            string? alias = tail.ResultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = tail.ResultBase + ci;
        }

        if (tail.MatchedRegs[1] >= 0)
        {
            int afterNull = b.MakeLabel();
            b.AddOp2(Opcode.If, tail.MatchedRegs[1], afterNull);
            foreach (var (ci, fn, na, star, _) in tail.AggInfoList)
                if (star || na == 0)
                    b.AddOp4Str(Opcode.AggStep, 0, 0, tail.ResultBase + ci, fn);
            b.ResolveLabel(afterNull);
        }

        foreach (var (ci, fn, _, _, _) in tail.AggInfoList)
            b.AddOp4Str(Opcode.AggFinal, tail.ResultBase + ci, tail.ResultBase + ci, 0, fn);

        foreach (var (ci, _) in tail.NonAggInfoList)
        {
            if (tail.AggregateJoinColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(tail.ResultExprs[ci].Expression!, tail.ResultBase + ci,
                    ctx, tail.AggregateJoinColumnRegs);
            else
                ExprCompiler.Compile(tail.ResultExprs[ci].Expression!, tail.ResultBase + ci, ctx);
        }

        EmitHavingAndResult(tail.Sel, tail.ResultBase, tail.NCols, endLabel, ctx, b, havingMap,
            tail.AggOutSorterCur, tail.NAggOrderBy, tail.AggOutSortBase, tail.Sel.OrderBy,
            tail.AggLimitReg, tail.AggOffsetReg, havingExprMap);
    }

    private static void EmitLegacyAggregateJoinLoopTail(LegacyAggregateJoinTailContext tail)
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
                    if (!tail.IsOuterKeyStreamingGroupBy)
                    {
                        EmitLegacyAggregateOuterNullRow(
                            tail,
                            cursor,
                            tail.MatchedRegs[i],
                            tail.HashJoinNoMatchLabel[i]);
                    }
                    else
                    {
                        b.ResolveLabel(tail.HashJoinNoMatchLabel[i]); // OKS: no action; accumulators stay null
                    }
                }

                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                continue;
            }

            int nextCursor = i == 0 && tail.HasOuterIndexPlan
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;

            if (tail.IsOuterKeyStreamingGroupBy && i == 0)
                EmitLegacyOuterKeyStreamingAggregateResult(tail, endLabel);

            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);
            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && !tail.IsOuterKeyStreamingGroupBy)
                EmitLegacyAggregateOuterNullRow(tail, cursor, tail.MatchedRegs[i]);
        }
    }

    private static void EmitGroupedAggregateResults(LegacyAggregateJoinTailContext tail)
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

        foreach (var (ci, slot) in drain.GroupedStoredNonAggInfoList)
            b.AddOp2(Opcode.SCopy, drain.DataRegBase + drain.TotalAggSlots + slot, drain.ResultBase + ci);

        foreach (var (ci, groupKeySlot) in drain.GroupedNonAggGroupKeyMap)
            b.AddOp2(Opcode.SCopy, drain.CurKeyBase + groupKeySlot, drain.ResultBase + ci);

        foreach (var (fn, register) in drain.HiddenHavingAggs)
            b.AddOp4Str(Opcode.AggStep, 0, 0, register, fn);

        foreach (var (fn, argCount, star, argSlot, register, _) in drain.HiddenWrappedAggs)
        {
            int argBase = star
                ? 0
                : drain.DataRegBase + drain.TotalAggSlots + drain.TotalStoredNonAggSlots + argSlot;
            b.AddOp4Str(Opcode.AggStep, argCount, argBase, register, fn);
        }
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
        drain.DataRegBase = ctx.AllocTemp(Math.Max(drain.TotalDataCols, 1));
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp2(Opcode.Null, 0, drain.PrevKeyBase + k);
        b.AddOp2(Opcode.Integer, 1, drain.FirstRowFlagReg);

        PrepareGroupedSorterDrainState(drain);

        EmitGroupedSorterDrainLoop(drain);

        b.ResolveLabel(drain.GroupEndLabel);
    }

    private static void EmitGroupedSorterDrainLoop(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;

        int grpReadTop = b.Vdbe.NOp;
        b.AddOp3(Opcode.SorterKeys, drain.GroupSorterCur, drain.CurKeyBase, drain.NGroupBy);

        int grpAccLabel = b.MakeLabel();
        b.AddOp2(Opcode.If, drain.FirstRowFlagReg, grpAccLabel);

        int grpChangedLabel = b.MakeLabel();
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp3(Opcode.Ne, drain.CurKeyBase + k, grpChangedLabel, drain.PrevKeyBase + k);
        b.AddOp2(Opcode.Goto, 0, grpAccLabel);

        b.ResolveLabel(grpChangedLabel);
        EmitGroupedSorterFinalResult(drain);

        for (int i = 0; i < drain.NCols; i++)
            b.AddOp2(Opcode.Null, 0, drain.ResultBase + i);

        b.ResolveLabel(grpAccLabel);
        b.AddOp2(Opcode.Integer, 0, drain.FirstRowFlagReg);
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp2(Opcode.SCopy, drain.CurKeyBase + k, drain.PrevKeyBase + k);

        if (drain.TotalDataCols > 0)
            b.AddOp3(Opcode.SorterData, drain.GroupSorterCur, drain.DataRegBase, drain.TotalDataCols);

        EmitGroupedSorterAccumulateRow(drain);

        b.AddOp2(Opcode.SorterNext, drain.GroupSorterCur, grpReadTop);

        EmitGroupedSorterFinalResult(drain);
    }

    private static GroupAggSpec BuildGroupAggSpec(
        int stateId,
        int nGroupBy,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns)
    {
        var argSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int nextArgSlot = 0;
        var funcs = new GroupAggFuncSpec[aggInfoList.Count];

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

        return new GroupAggSpec
        {
            StateId = stateId,
            KeyCount = nGroupBy,
            ArgSlotCount = nextArgSlot,
            Functions = funcs,
            GroupKeyResultColumns = groupKeyResultColumns
        };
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
