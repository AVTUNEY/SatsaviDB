using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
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

    private sealed class GroupedAggregateExecutionState
    {
        public bool UseJoinHashAgg;
        public int GroupAggStateId = -1;
        public GroupAggSpec? GroupAggSpec;
        public int GroupKeyBase = -1;
        public int GroupArgBase = -1;
        public int GroupSortBase = -1;
        public int GroupSorterCursor = -1;
    }

    private sealed class PhysicalAggregateJoinTailContext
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
        public Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> TvfJoinInfo = [];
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
}
