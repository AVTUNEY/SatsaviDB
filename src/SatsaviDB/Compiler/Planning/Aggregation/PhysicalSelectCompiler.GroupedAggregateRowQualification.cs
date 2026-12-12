using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static Dictionary<(int Cursor, int Column), int>? EmitGroupedAggregateRowQualification(
        GroupedAggregateRowQualificationContext qualification)
    {
        var sel = qualification.Sel;
        var b = qualification.Builder;
        var ctx = qualification.CompileCtx;
        var resultExprs = qualification.ResultExprs;
        var cursorMap = qualification.CursorMap;
        var columnRegs = qualification.ColumnRegs;
        var lateWhere = qualification.LateWhere;

        var inputs = new InnerJoinLoopInputs
        {
            JoinOnConds = qualification.JoinOnConds,
            MatchedRegs = qualification.MatchedRegs,
            RowidProbeExpr = qualification.RowidProbeExpr,
            IndexProbe = qualification.IndexProbe,
            IndexProbeRowidOnly = qualification.IndexProbeRowidOnly,
            IdxProbeCursor = qualification.IdxProbeCursor,
            IdxProbeKeyReg = qualification.IdxProbeKeyReg,
            IdxProbeKeyCols = qualification.IdxProbeKeyCols,
            InnerIndexInfo = qualification.InnerIndexInfo,
            InnerTableInfo = qualification.InnerTableInfo,
            InnerIndexCoversJoinBody = qualification.InnerIndexCoversJoinBody,
            HashJoinKey = qualification.HashJoinKey,
            HashJoinHtId = qualification.HashJoinHtId,
            HashJoinMatchReg = qualification.HashJoinMatchReg,
            TvfJoinInfo = qualification.TvfJoinInfo,
            CoveredCacheExpressions = i => IndexProbeCacheExpressions(resultExprs, sel.OrderBy, lateWhere,
                qualification.IndexProbe[i]!.Value.Residual, sel.Having, qualification.JoinOnConds, i, sel.GroupBy),
            RowidProbeExistsOnly = i => InnerCursorUnusedAfterPlanning(lateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                resultExprs, qualification.AggInfoList, qualification.NonAggInfoList, cursorMap[i].cursor, ctx) &&
                !LaterJoinsReadCursor(sel.From, qualification.JoinOnConds, i, cursorMap[i].cursor, ctx),
        };
        qualification.LoopInputs = inputs;
        if (cursorMap.Count > 0)
            qualification.LoopFrame = EmitInnerJoinLoopHeads(inputs, cursorMap, ctx, b, ref columnRegs);

        if (lateWhere != null)
        {
            int whereReg = ctx.AllocTemp();
            CompileWithOptionalCache(lateWhere, whereReg, ctx, columnRegs);
            b.AddOp2(Opcode.IfNot, whereReg, qualification.SkipLabel);
        }

        return columnRegs;
    }
}
