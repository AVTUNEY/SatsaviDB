using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private const ushort NotExistsExistsOnly = 0x01;
    private const ushort NotExistsPayloadCache = 0x02;
    private const ushort NotExistsPayloadCacheOnRepeat = 0x04;
    private const string CompilerMarker = "general select compiler";

    internal static void EmitSelect(
        Select sel,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
    {
        sel = SelectNormalizer.NormalizeForCompilation(sel, schema, caseSensitiveLike);
        var selectPlan = SelectPlanBuilder.Build(sel, schema, caseSensitiveLike, out var plannedForExecution);
        sel = plannedForExecution;
        PlanInvariantValidator.Validate(sel, selectPlan, schema);
        var logicalExecutionAccessPath = TryBuildLogicalExecutionAccessPath(sel, schema, caseSensitiveLike);

        int initAddr = b.AddOp1(Opcode.Init, 0);

        var ctx = new CompileContext { Builder = b, Schema = schema };

        if (TryCompileRecursiveCounterMax(sel, b, ctx, initAddr))
            return;

        if (TryCompileRecursiveCounterSum(sel, b, ctx, initAddr))
            return;

        if (TryCompileRecursiveCounterProjection(sel, b, ctx, initAddr))
            return;

        int cursorCount = 0;
        var sourceSetup = PreparePhysicalSources(sel, b, schema, pool, ctx, ref cursorCount);
        var cursorMap = sourceSetup.CursorMap;

        b.JumpHere(initAddr);

        b.AddOp4Str(Opcode.Noop, 0, 0, 0, CompilerMarker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        MaterializePhysicalCtes(sel, b, schema, ctx, ref cursorCount, cursorMap);
        var materializedSources = MaterializePhysicalSources(sourceSetup, b, ctx, cursorMap);
        var rTreeCursors = materializedSources.RTreeCursors;
        var tvfJoinInfo = materializedSources.TvfJoinInfo;

        var resultShape = AnalyzePhysicalResultShape(sel, ctx);
        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;
        bool isAgg = resultShape.IsAggregate;
        bool hasWindowFuncs = resultShape.HasWindowFunctions;

        if (TryCompilePhysicalFastPath(sel, resultShape, schema, ctx, b, ref cursorCount, cursorMap))
            return;

        if (TryCompilePhysicalWindowSelect(sel, resultShape, ctx, b, ref cursorCount, cursorMap))
            return;

        if (!isAgg)
        {

            int nOrderBy = sel.OrderBy?.Count ?? 0;
            bool hasOrderBy = nOrderBy > 0;

            int limitReg = -1;
            int offsetReg = -1;
            if (sel.Limit != null)
            {
                limitReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            }
            if (sel.Offset != null)
            {
                offsetReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Offset, offsetReg, ctx);
            }

            int limitZeroLabel = -1;
            if (limitReg >= 0)
            {
                limitZeroLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, limitReg, limitZeroLabel);
            }

            if (TryCompilePhysicalNoFromSelect(sel, resultShape, ctx, b, limitReg, offsetReg, limitZeroLabel))
                return;

            if (cursorMap.Count == 1 && ctx.Tables.Count == 1 &&
                TryCompileIndexedOrRowidUnion(sel, resultExprs, schema, ctx, b, ref cursorCount, limitReg, offsetReg, limitZeroLabel))
            {
                return;
            }

            var orderPlanning = PlanPhysicalOrderHandling(
                sel,
                selectPlan,
                logicalExecutionAccessPath,
                schema,
                ctx,
                hasOrderBy,
                hasWindowFuncs,
                caseSensitiveLike,
                cursorMap);
            IndexInfo? matchingCompositeIndex = orderPlanning.MatchingCompositeIndex;
            bool canSkipSorter = orderPlanning.CanSkipSorter;
            bool reverseIndexScan = orderPlanning.ReverseIndexScan;
            List<WhereTerm>? singleTableTerms = orderPlanning.SingleTableTerms;
            QueryPlan? singleTablePlan = orderPlanning.SingleTablePlan;
            bool plannedIndexProvidesOrder = orderPlanning.PlannedIndexProvidesOrder;

            var orderOutputSetup = SetupPhysicalOrderOutput(
                sel,
                resultShape,
                orderPlanning,
                ctx,
                b,
                hasOrderBy,
                nOrderBy,
                ref cursorCount);
            int sorterCursor = orderOutputSetup.SorterCursor;
            int sortBase = orderOutputSetup.SortBase;
            int indexCursorForOrder = orderOutputSetup.IndexCursorForOrder;

            if (cursorMap.Count == 1 && ctx.Tables.Count >= 1)
            {
                var (tAlias, tInfo, tCursor) = ctx.Tables[0];

                if (TryCompilePhysicalDistinctIndexShortcut(
                    sel,
                    resultShape,
                    schema,
                    ctx,
                    b,
                    hasOrderBy,
                    hasWindowFuncs,
                    limitReg,
                    limitZeroLabel,
                    ref cursorCount))
                {
                    return;
                }

                if (TryCompilePhysicalOrderedIndexShortcut(
                    sel,
                    resultShape,
                    matchingCompositeIndex,
                    tInfo,
                    tCursor,
                    ctx,
                    b,
                    hasOrderBy,
                    hasWindowFuncs,
                    reverseIndexScan,
                    indexCursorForOrder,
                    limitReg,
                    offsetReg,
                    limitZeroLabel,
                    ref cursorCount))
                {
                    return;
                }

                var terms = singleTableTerms ?? CollectWhereTerms(sel.Where);
                if (!ReferenceEquals(terms, singleTableTerms) && terms.Count == 0 && sel.Where != null)
                {
                    var orInTerm = TryExtractOrAsInList(sel.Where);
                    if (orInTerm != null) terms.Add(orInTerm.Value);
                }
                var qplan = singleTablePlan
                    ?? logicalExecutionAccessPath
                    ?? selectPlan.SingleTableAccessPath
                    ?? SelectQueryPlan(terms, tAlias ?? tInfo.Name, tInfo, schema, caseSensitiveLike, sel.Where);
                MarkUntrackedResidualIfNeeded(sel.Where, qplan);
                var indexCodegen = new PhysicalSelectCodegenContext(
                    sel,
                    resultShape,
                    qplan,
                    tInfo,
                    schema,
                    ctx,
                    b,
                    cursorCount,
                    tCursor,
                    limitReg,
                    offsetReg,
                    limitZeroLabel,
                    hasOrderBy,
                    nOrderBy,
                    sortBase,
                    sorterCursor);

                if (TryCompilePhysicalRowidEquality(
                    sel,
                    resultShape,
                    qplan,
                    ctx,
                    b,
                    tCursor,
                    limitReg,
                    offsetReg,
                    limitZeroLabel))
                {
                    return;
                }
                else if (!sel.Distinct && !hasOrderBy && TryCompilePhysicalRowidRange(
                    sel,
                    resultShape,
                    qplan,
                    tInfo,
                    ctx,
                    b,
                    tCursor,
                    limitReg,
                    offsetReg,
                    limitZeroLabel))
                {
                    return;
                }
                else if (!sel.Distinct &&
                         (qplan.Type == QueryPlan.PlanType.IndexEquality ||
                          qplan.Type == QueryPlan.PlanType.IndexRange ||
                          qplan.Type == QueryPlan.PlanType.IndexIsNull))
                {
                    if (TryCompilePhysicalIndexAccess(indexCodegen))
                    {
                        cursorCount = indexCodegen.CursorCount;
                        return;
                    }
                }
                else if (qplan.Type == QueryPlan.PlanType.IndexMultiPoint && !sel.Distinct)
                {
                    if (TryCompilePhysicalIndexMultiPoint(indexCodegen))
                    {
                        cursorCount = indexCodegen.CursorCount;
                        return;
                    }
                }
                else if (qplan.Type == QueryPlan.PlanType.IndexLikePrefixRange &&
                         qplan.LikePrefixes != null &&
                         !hasOrderBy &&
                         !sel.Distinct)
                {
                    if (TryCompilePhysicalIndexLikePrefixRange(indexCodegen))
                    {
                        cursorCount = indexCodegen.CursorCount;
                        return;
                    }
                }
            }

            var physicalJoinStrategies = selectPlan.JoinStrategies;
            var joinAnalysis = AnalyzePhysicalJoins(
                sel,
                cursorMap,
                physicalJoinStrategies,
                tvfJoinInfo,
                rTreeCursors,
                ctx,
                schema);
            var joinOnConds = joinAnalysis.JoinOnConds;
            var matchedRegs = joinAnalysis.MatchedRegs;
            var rowidProbeExpr = joinAnalysis.RowidProbeExpr;
            var indexProbe = joinAnalysis.IndexProbe;
            var idxProbeCursor = joinAnalysis.IdxProbeCursor;
            var idxProbeKeyReg = joinAnalysis.IdxProbeKeyReg;
            var idxProbeKeyCols = joinAnalysis.IdxProbeKeyCols;
            var innerIndexInfo = joinAnalysis.InnerIndexInfo;
            var innerTableInfo = joinAnalysis.InnerTableInfo;
            var innerIndexCoversJoinBody = joinAnalysis.InnerIndexCoversJoinBody;
            var hashJoinKey = joinAnalysis.HashJoinKey;
            var hashJoinHtId = joinAnalysis.HashJoinHtId;
            var hashJoinMatchReg = joinAnalysis.HashJoinMatchReg;

            int baseReg = hasOrderBy ? -1 : ctx.AllocTemp(Math.Max(nCols, 1));

            int distinctSetReg = -1;
            int distinctKeyReg = -1;
            if (sel.Distinct && !hasOrderBy)
            {
                distinctSetReg = ctx.AllocTemp();
                distinctKeyReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, distinctSetReg);
            }

            Expr? earlyWhere = null;
            Expr? lateWhere = sel.Where;
            if (sel.Where != null && cursorMap.Count > 1)
                SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out earlyWhere, out lateWhere);

            Expr? ftsScanQuery = null;
            if (cursorMap.Count > 0)
            {
                if (TryExtractFtsMatch(earlyWhere, cursorMap[0].cursor, ctx, out var earlyFtsQuery, out var earlyResidual))
                {
                    ftsScanQuery = earlyFtsQuery;
                    earlyWhere = earlyResidual;
                }
                else if (TryExtractFtsMatch(lateWhere, cursorMap[0].cursor, ctx, out var lateFtsQuery, out var lateResidual))
                {
                    ftsScanQuery = lateFtsQuery;
                    lateWhere = lateResidual;
                }
            }

            int skipLabel = b.MakeLabel();
            int outerAdvanceLabel = b.MakeLabel();
            var outerAccess = PlanPhysicalOuterAccess(
                sel,
                resultExprs,
                cursorMap,
                earlyWhere,
                lateWhere,
                joinAnalysis,
                ctx,
                schema,
                b,
                caseSensitiveLike,
                ref cursorCount,
                out earlyWhere);
            QueryPlan? outerIndexPlan = outerAccess.IndexPlan;
            int outerIndexCursor = outerAccess.IndexCursor;
            int outerIndexKeyReg = outerAccess.IndexKeyReg;
            int outerIndexKeyCols = outerAccess.IndexKeyCols;
            int outerIndexRowidReg = outerAccess.IndexRowidReg;
            int outerInValueCursor = outerAccess.InValueCursor;
            int outerInValueAdvanceLabel = outerAccess.InValueAdvanceLabel;
            int outerInValueLoopTop = outerAccess.InValueLoopTop;
            IndexInfo? outerIndexInfo = outerAccess.IndexInfo;
            TableInfo? outerTableInfo = outerAccess.TableInfo;
            bool outerIndexCoversJoinBody = outerAccess.IndexCoversJoinBody;
            Dictionary<(int Cursor, int Column), int>? outerCoveredColumnRegs = outerAccess.CoveredColumnRegs;
            QueryPlan? outerRowidPlan = outerAccess.RowidPlan;
            int outerRowidKeyReg = outerAccess.RowidKeyReg;
            int outerRowidUpperReg = outerAccess.RowidUpperReg;

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if (indexProbe[i] == null || innerIndexInfo[i] == null || innerTableInfo[i] == null)
                    continue;
                if (matchedRegs[i] >= 0)
                    continue;

                innerIndexCoversJoinBody[i] = CanUseCoveredOuterIndexJoinScan(
                    innerIndexInfo[i]!,
                    innerTableInfo[i]!,
                    cursorMap[i].cursor,
                    lateWhere,
                    lateWhere,
                    joinOnConds,
                    sel.OrderBy,
                    resultExprs,
                    ctx);
            }

            var loopTops = new List<int>();
            Dictionary<(int Cursor, int Column), int>? predicateColumnRegs = outerCoveredColumnRegs;
            InnerJoinLoopFrame? joinLoopFrame = null;
            var joinLoopInputs = new InnerJoinLoopInputs
            {
                JoinOnConds = joinOnConds,
                MatchedRegs = matchedRegs,
                RowidProbeExpr = rowidProbeExpr,
                IndexProbe = indexProbe,
                IdxProbeCursor = idxProbeCursor,
                IdxProbeKeyReg = idxProbeKeyReg,
                IdxProbeKeyCols = idxProbeKeyCols,
                InnerIndexInfo = innerIndexInfo,
                InnerTableInfo = innerTableInfo,
                InnerIndexCoversJoinBody = innerIndexCoversJoinBody,
                HashJoinKey = hashJoinKey,
                HashJoinHtId = hashJoinHtId,
                HashJoinMatchReg = hashJoinMatchReg,
                TvfJoinInfo = tvfJoinInfo,
                RTreeCursors = rTreeCursors,
                RTreeWhere = sel.Where,
                CoveredCacheExpressions = i => IndexProbeCacheExpressions(
                    resultExprs, sel.OrderBy, lateWhere, indexProbe[i]!.Value.Residual, null, joinOnConds, i),
            };
            if (cursorMap.Count > 0)
            {
                OpenPhysicalJoinIndexProbes(joinAnalysis, cursorMap, ctx, b, ref cursorCount);
                EmitPhysicalHashJoinBuilds(joinAnalysis, cursorMap, ctx, b);

                EmitRTreeFilterIfNeeded(cursorMap[0].cursor, rTreeCursors, sel.Where, ctx, b);
                if (ftsScanQuery != null && FindTableForCursor(ctx, cursorMap[0].cursor) is { } ftsTable)
                {
                    int ftsQueryReg = ctx.AllocTemp();
                    ExprCompiler.Compile(ftsScanQuery, ftsQueryReg, ctx);
                    b.AddOp4Str(Opcode.FtsScan, cursorMap[0].cursor, ftsQueryReg, 0, ftsTable.Name);
                }
                EmitPhysicalOuterAccessStart(outerAccess, cursorMap, ctx, b);
                outerInValueAdvanceLabel = outerAccess.InValueAdvanceLabel;
                outerInValueLoopTop = outerAccess.InValueLoopTop;
                loopTops.Add(b.Vdbe.NOp);
                EmitPhysicalOuterAccessCurrentRow(outerAccess, cursorMap, outerAdvanceLabel, ctx, b);
                outerCoveredColumnRegs = outerAccess.CoveredColumnRegs;
                if (earlyWhere != null)
                {
                    if (!ExprCompiler.TryEmitJumpIfFalse(earlyWhere, outerAdvanceLabel, ctx, outerCoveredColumnRegs))
                    {
                        int earlyCondReg = ctx.AllocTemp();
                        if (outerCoveredColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(earlyWhere, earlyCondReg, ctx, outerCoveredColumnRegs);
                        else
                            ExprCompiler.Compile(earlyWhere, earlyCondReg, ctx);
                        b.AddOp2(Opcode.IfNot, earlyCondReg, outerAdvanceLabel);
                    }
                }
                predicateColumnRegs = outerCoveredColumnRegs;
                joinLoopFrame = EmitInnerJoinLoopHeads(joinLoopInputs, cursorMap, ctx, b, ref predicateColumnRegs);
            }

            if (lateWhere != null)
            {
                predicateColumnRegs = predicateColumnRegs != null
                    ? new Dictionary<(int Cursor, int Column), int>(predicateColumnRegs)
                    : new Dictionary<(int Cursor, int Column), int>(4);
                if (!ExprCompiler.TryEmitJumpIfFalse(lateWhere, skipLabel, ctx, predicateColumnRegs))
                {
                    int condReg = ctx.AllocTemp();
                    if (predicateColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(lateWhere, condReg, ctx, predicateColumnRegs);
                    else
                        ExprCompiler.Compile(lateWhere, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }
            }

            if (hasOrderBy && !canSkipSorter)
            {
                if (matchingCompositeIndex != null)
                {

                }
                else
                {
                    bool emittedSorterCheck = false;
                    var sorterColumnRegs = predicateColumnRegs ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nOrderBy * 2));
                    if (sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
                        sel.Offset == null &&
                        !sel.WithTies &&
                        TryGetOrderByColumnProduct(sel, ctx, out int productCursor, out int productLeftCol, out int productRightCol))
                    {
                        b.AddOp4(Opcode.SorterCheckColumnProduct, sorterCursor, skipLabel, productCursor,
                            new P4Union { Ai = new[] { productLeftCol, productRightCol, sortBase } },
                            P4Type.IntArray);
                        emittedSorterCheck = true;
                    }
                    else
                    {
                        for (int k = 0; k < nOrderBy; k++)
                            ExprCompiler.CompileWithColumnCache(sel.OrderBy![k].Expr, sortBase + k, ctx, sorterColumnRegs);
                    }

                    if (!emittedSorterCheck &&
                        sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
                        sel.Offset == null &&
                        !sel.WithTies)
                    {
                        b.AddOp3(Opcode.SorterCheck, sorterCursor, skipLabel, sortBase);
                    }

                    for (int k = 0; k < nCols; k++)
                    {
                        if (!ExprCompiler.TryCopyCachedColumn(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx, sorterColumnRegs))
                            ExprCompiler.CompileWithColumnCache(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx, sorterColumnRegs);
                    }

                    int sorterInsert = b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                    if (emittedSorterCheck ||
                        sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
                        sel.Offset == null && !sel.WithTies)
                    {
                        b.Vdbe.AOp[sorterInsert].P5 = 1;
                    }
                }
            }
            else if (canSkipSorter)
            {
                int directBaseReg = ctx.AllocTemp(Math.Max(nCols, 1));
                if (offsetReg >= 0 && !sel.Distinct)
                {
                    int dontSkipL = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipLabel);
                    b.ResolveLabel(dontSkipL);
                }

                EmitPhysicalDirectProjectionResult(
                    resultExprs,
                    sel.Distinct,
                    directBaseReg,
                    predicateColumnRegs,
                    distinctSetReg,
                    distinctKeyReg,
                    skipLabel,
                    ctx,
                    b,
                    allowCachedThenCompiled: true,
                    offsetAfterDistinctReg: sel.Distinct ? offsetReg : -1);

                int limitHitLabel = -1;
                if (limitReg >= 0)
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }

                b.ResolveLabel(skipLabel);

                EmitPhysicalJoinLoopTail(new PhysicalJoinLoopTailContext
                {
                    Builder = b,
                    CursorMap = cursorMap,
                    LoopTops = loopTops,
                    InnerInputs = joinLoopInputs,
                    InnerFrame = joinLoopFrame,
                    OuterAdvanceLabel = outerAdvanceLabel,
                    OuterIndexCursor = outerIndexCursor,
                    OuterInValueCursor = outerInValueCursor,
                    OuterInValueAdvanceLabel = outerInValueAdvanceLabel,
                    OuterInValueLoopTop = outerInValueLoopTop
                });

                if (limitReg >= 0) b.ResolveLabel(limitHitLabel);
                EmitPhysicalResultMetadata(resultExprs, nCols, -1, limitZeroLabel, b);
                return;
            }
            else
            {

                if (offsetReg >= 0 && !sel.Distinct)
                {
                    int dontSkipL = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipLabel);
                    b.ResolveLabel(dontSkipL);
                }

                EmitPhysicalDirectProjectionResult(
                    resultExprs,
                    sel.Distinct,
                    baseReg,
                    predicateColumnRegs,
                    distinctSetReg,
                    distinctKeyReg,
                    skipLabel,
                    ctx,
                    b,
                    allowCachedThenCompiled: false,
                    offsetAfterDistinctReg: sel.Distinct ? offsetReg : -1);

                int limitHitLabel = -1;
                if (limitReg >= 0)
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }

                b.ResolveLabel(skipLabel);

                EmitPhysicalJoinLoopTail(new PhysicalJoinLoopTailContext
                {
                    Builder = b,
                    CursorMap = cursorMap,
                    LoopTops = loopTops,
                    InnerInputs = joinLoopInputs,
                    InnerFrame = joinLoopFrame,
                    OuterAdvanceLabel = outerAdvanceLabel,
                    OuterIndexCursor = outerIndexCursor,
                    OuterInValueCursor = outerInValueCursor,
                    OuterInValueAdvanceLabel = outerInValueAdvanceLabel,
                    OuterInValueLoopTop = outerInValueLoopTop
                });

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    var fi2 = sel.From[i];
                    if ((fi2.Join & JoinType.Full) == 0) continue;

                    int leftCursor = cursorMap[i - 1].cursor;
                    int rightCursor = cursorMap[i].cursor;

                    EmitPhysicalFullOuterUnmatchedRows(leftCursor, rightCursor, joinOnConds[i], ctx, b, () =>
                    {
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                        b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                        if (limitReg >= 0)
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                    });
                }

                if (limitReg >= 0) b.ResolveLabel(limitHitLabel);
                EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
                return;
            }

            b.ResolveLabel(skipLabel);
            EmitPhysicalJoinLoopTail(new PhysicalJoinLoopTailContext
            {
                Builder = b,
                CursorMap = cursorMap,
                LoopTops = loopTops,
                InnerInputs = joinLoopInputs,
                InnerFrame = joinLoopFrame,
                OuterAdvanceLabel = outerAdvanceLabel,
                OuterIndexCursor = outerIndexCursor,
                OuterInValueCursor = outerInValueCursor,
                OuterInValueAdvanceLabel = outerInValueAdvanceLabel,
                OuterInValueLoopTop = outerInValueLoopTop
            });

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if ((sel.From[i].Join & JoinType.Full) == 0)
                    continue;

                EmitPhysicalFullOuterUnmatchedRows(cursorMap[i - 1].cursor, cursorMap[i].cursor, joinOnConds[i], ctx, b,
                    () => EmitPhysicalOrderedSorterRow(sel, resultExprs, sorterCursor, sortBase, nOrderBy, nCols, ctx, b));
            }

            EmitPhysicalOrderedResultDrain(
                sel,
                resultExprs,
                sorterCursor,
                indexCursorForOrder,
                matchingCompositeIndex,
                reverseIndexScan,
                cursorMap,
                nCols,
                nOrderBy,
                limitReg,
                offsetReg,
                limitZeroLabel,
                ctx,
                b);
        }
        else
        {
            CompilePhysicalAggregateSelect(
                sel,
                selectPlan,
                schema,
                caseSensitiveLike,
                ctx,
                b,
                cursorMap,
                rTreeCursors,
                tvfJoinInfo,
                resultExprs,
                nCols,
                ref cursorCount);
            return;
        }

        EmitPhysicalResultMetadata(resultExprs, nCols, -1, 0, b);
    }

}
