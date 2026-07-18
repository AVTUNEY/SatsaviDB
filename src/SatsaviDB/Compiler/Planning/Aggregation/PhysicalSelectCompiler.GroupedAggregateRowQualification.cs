using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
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
}
