using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static bool TryCompileLegacyIndexAccess(
        Select sel,
        LegacyResultShape resultShape,
        QueryPlan qplan,
        TableInfo table,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        int tableCursor,
        int limitReg,
        int offsetReg,
        int limitZeroLabel,
        bool hasOrderBy,
        int orderByCount,
        int sortBase,
        int sorterCursor)
    {
        if (qplan.Type != QueryPlan.PlanType.IndexEquality &&
            qplan.Type != QueryPlan.PlanType.IndexRange &&
            qplan.Type != QueryPlan.PlanType.IndexIsNull)
            return false;

        var index = schema.FindIndex(qplan.IndexName!);
        if (index == null)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        var coveringReplacement = FindCoveringReplacementIndex(
            schema,
            table,
            qplan,
            resultExprs,
            sel.Where,
            sel.OrderBy,
            sel.WithTies,
            sel.Distinct,
            ctx);
        if (coveringReplacement != null)
        {
            index = coveringReplacement;
            qplan.IndexName = coveringReplacement.Name;
        }

        bool reverseRangeScan = false;
        bool canUseIndexOrder = hasOrderBy;
        if (canUseIndexOrder)
        {
            canUseIndexOrder = TryUseIndexForSingleColumnOrder(
                index,
                sel.OrderBy,
                sel.WithTies,
                sel.Distinct,
                out reverseRangeScan);
            if (!canUseIndexOrder)
            {
                canUseIndexOrder = TryUseIndexForEqualityPrefixOrder(
                    index,
                    qplan,
                    sel.OrderBy,
                    sel.WithTies,
                    sel.Distinct,
                    out reverseRangeScan);
            }
        }

        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, qplan.IndexName!);

        int prefixKeyCols = qplan.IndexPrefixTerms?.Count ?? 0;
        int indexKeyCols = qplan.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
            ? prefixKeyCols
            : prefixKeyCols + 1;
        int keyReg = ctx.AllocTemp(indexKeyCols);
        int indexExitLabel = b.MakeLabel();

        void CompileIndexPrefix(int destReg)
        {
            if (qplan.IndexPrefixTerms == null) return;
            for (int pk = 0; pk < qplan.IndexPrefixTerms.Count; pk++)
                ExprCompiler.Compile(qplan.IndexPrefixTerms[pk].ValueExpr, destReg + pk, ctx);
        }

        if (qplan.Type == QueryPlan.PlanType.IndexEquality)
        {
            if (prefixKeyCols > 0)
                CompileIndexPrefix(keyReg);
            else
                ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, keyReg, ctx);
            b.AddOp4Int(reverseRangeScan ? Opcode.SeekLE : Opcode.SeekGE, indexCursor, indexExitLabel, keyReg, indexKeyCols);
        }
        else if (qplan.Type == QueryPlan.PlanType.IndexIsNull)
        {
            b.AddOp2(Opcode.Null, 0, keyReg);
            b.AddOp2(Opcode.Rewind, indexCursor, indexExitLabel);
        }
        else
        {
            if (canUseIndexOrder && reverseRangeScan)
            {
                if (qplan.UpperBound != null)
                {
                    CompileIndexPrefix(keyReg);
                    if (prefixKeyCols == 0)
                        ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, keyReg, ctx);
                    else
                        ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
                    var seekOp = qplan.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT;
                    b.AddOp4Int(seekOp, indexCursor, indexExitLabel, keyReg, indexKeyCols);
                }
                else
                {
                    b.AddOp2(Opcode.Last, indexCursor, indexExitLabel);
                }
            }
            else if (qplan.LowerBound != null)
            {
                CompileIndexPrefix(keyReg);
                if (prefixKeyCols == 0)
                    ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, keyReg, ctx);
                else
                    ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
                var seekOp = qplan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                b.AddOp4Int(seekOp, indexCursor, indexExitLabel, keyReg, indexKeyCols);
            }
            else if (prefixKeyCols > 0)
            {
                CompileIndexPrefix(keyReg);
                b.AddOp4Int(Opcode.SeekGE, indexCursor, indexExitLabel, keyReg, prefixKeyCols);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, indexCursor, indexExitLabel);
            }
        }

        var residualWhere = RemovePlannedAccessTerms(sel.Where, qplan);
        Dictionary<string, int>? coveredPredicateStringLiteralRegs = null;
        bool canUseCoveredPredicateStringFastPath = false;
        if (qplan.RemainingTerms.Count > 0 &&
            (!hasOrderBy || canUseIndexOrder) &&
            CanUseCoveredIndexResult(index, table, resultExprs, ctx) &&
            CanEvaluatePredicateFromCoveredIndex(index, table, residualWhere, ctx))
        {
            canUseCoveredPredicateStringFastPath = CanEmitCoveredIndexStringJumpIfFalse(
                residualWhere!,
                index,
                table,
                tableCursor,
                ctx);
            if (!canUseCoveredPredicateStringFastPath)
                coveredPredicateStringLiteralRegs = HoistStringLiteralRegs(residualWhere, ctx, b);
        }

        int indexLoopTop = b.Vdbe.NOp;

        if (qplan.Type == QueryPlan.PlanType.IndexEquality ||
            qplan.Type == QueryPlan.PlanType.IndexIsNull)
        {
            b.AddOp4Int(reverseRangeScan ? Opcode.IdxLT : Opcode.IdxGT, indexCursor, indexExitLabel, keyReg, indexKeyCols);
        }
        else if (qplan.UpperBound != null)
        {
            int upperKeyReg = ctx.AllocTemp(indexKeyCols);
            CompileIndexPrefix(upperKeyReg);
            ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, upperKeyReg + prefixKeyCols, ctx);
            var stopOp = qplan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
            b.AddOp4Int(stopOp, indexCursor, indexExitLabel, upperKeyReg, indexKeyCols);
        }
        else if (prefixKeyCols > 0)
        {
            int prefixStopKeyReg = ctx.AllocTemp(prefixKeyCols);
            CompileIndexPrefix(prefixStopKeyReg);
            b.AddOp4Int(Opcode.IdxGT, indexCursor, indexExitLabel, prefixStopKeyReg, prefixKeyCols);
        }

        if (canUseIndexOrder && reverseRangeScan && qplan.Type == QueryPlan.PlanType.IndexRange && qplan.LowerBound != null)
        {
            int reverseLowerKeyReg = ctx.AllocTemp(indexKeyCols);
            CompileIndexPrefix(reverseLowerKeyReg);
            if (prefixKeyCols == 0)
                ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, reverseLowerKeyReg, ctx);
            else
                ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, reverseLowerKeyReg + prefixKeyCols, ctx);
            var stopOp = qplan.LowerOp == ">=" ? Opcode.IdxLT : Opcode.IdxLE;
            b.AddOp4Int(stopOp, indexCursor, indexExitLabel, reverseLowerKeyReg, indexKeyCols);
        }

        int indexRowidReg = -1;
        int EnsureIndexRowidReg()
        {
            if (indexRowidReg < 0)
            {
                indexRowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, indexCursor, indexRowidReg);
            }
            return indexRowidReg;
        }

        if (qplan.RemainingTerms.Count == 0 &&
            (!hasOrderBy || canUseIndexOrder) &&
            CanUseCoveredIndexResult(index, table, resultExprs, ctx))
        {
            int coveredSkipLabel = -1;
            if (offsetReg >= 0)
            {
                int dontSkipCovered = b.MakeLabel();
                coveredSkipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipCovered);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, coveredSkipLabel);
                b.ResolveLabel(dontSkipCovered);
            }

            int baseRegCovered = ctx.AllocTemp(Math.Max(nCols, 1));
            TryEmitCoveredIndexResult(
                index,
                table,
                resultExprs,
                indexCursor,
                EnsureIndexRowidReg(),
                baseRegCovered,
                ctx,
                b);
            b.AddOp2(Opcode.ResultRow, baseRegCovered, nCols);

            if (limitReg >= 0)
            {
                int limitHitCovered = b.MakeLabel();
                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitCovered);
                if (coveredSkipLabel != -1) b.ResolveLabel(coveredSkipLabel);
                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, indexLoopTop);
                b.ResolveLabel(indexExitLabel);
                b.ResolveLabel(limitHitCovered);
            }
            else
            {
                if (coveredSkipLabel != -1) b.ResolveLabel(coveredSkipLabel);
                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, indexLoopTop);
                b.ResolveLabel(indexExitLabel);
            }

            EmitLegacyResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
            return true;
        }

        if (qplan.RemainingTerms.Count > 0 &&
            (!hasOrderBy || canUseIndexOrder) &&
            CanUseCoveredIndexResult(index, table, resultExprs, ctx) &&
            CanEvaluatePredicateFromCoveredIndex(index, table, residualWhere, ctx))
        {
            var prefixColumnRegs = BuildIndexPrefixColumnCache(
                index,
                table,
                tableCursor,
                qplan,
                keyReg);
            var coveredPredicateColumnRegs = prefixColumnRegs != null
                ? new Dictionary<(int Cursor, int Column), int>(prefixColumnRegs)
                : new Dictionary<(int Cursor, int Column), int>(2);

            int coveredPredicateSkip = b.MakeLabel();
            if (!canUseCoveredPredicateStringFastPath ||
                !TryEmitCoveredIndexStringJumpIfFalse(
                    residualWhere!,
                    coveredPredicateSkip,
                    index,
                    table,
                    tableCursor,
                    indexCursor,
                    ctx))
            {
                var requiredCoveredPredicateColumns = CollectReferencedTableColumnsForCache(
                    table,
                    tableCursor,
                    ctx,
                    new Expr?[] { residualWhere });
                coveredPredicateColumnRegs = EmitCoveredIndexColumnCache(
                    index,
                    table,
                    tableCursor,
                    indexCursor,
                    CoveredCacheNeedsRowid(table, requiredCoveredPredicateColumns) ? EnsureIndexRowidReg() : -1,
                    ctx,
                    b,
                    requiredCoveredPredicateColumns,
                    prefixColumnRegs);

                if (!TryEmitJumpIfFalseWithHoistedStringLiterals(
                        residualWhere!,
                        coveredPredicateSkip,
                        ctx,
                        coveredPredicateColumnRegs,
                        coveredPredicateStringLiteralRegs) &&
                    !ExprCompiler.TryEmitJumpIfFalse(residualWhere!, coveredPredicateSkip, ctx, coveredPredicateColumnRegs))
                    throw new InvalidOperationException("Covered index predicate could not be compiled.");
            }

            if (offsetReg >= 0)
            {
                int dontSkipCoveredPredicate = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipCoveredPredicate);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, coveredPredicateSkip);
                b.ResolveLabel(dontSkipCoveredPredicate);
            }

            int coveredPredicateBase = ctx.AllocTemp(Math.Max(nCols, 1));
            var requiredCoveredProjectionColumns = CollectReferencedTableColumnsForCache(
                table,
                tableCursor,
                ctx,
                resultExprs,
                orderBy: null);
            var coveredProjectionColumnRegs = EmitCoveredIndexColumnCache(
                index,
                table,
                tableCursor,
                indexCursor,
                CoveredCacheNeedsRowid(table, requiredCoveredProjectionColumns) ? EnsureIndexRowidReg() : -1,
                ctx,
                b,
                requiredCoveredProjectionColumns,
                coveredPredicateColumnRegs);
            for (int i = 0; i < nCols; i++)
            {
                if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, coveredPredicateBase + i, ctx, coveredProjectionColumnRegs))
                    ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, coveredPredicateBase + i, ctx, coveredProjectionColumnRegs);
            }
            b.AddOp2(Opcode.ResultRow, coveredPredicateBase, nCols);

            if (limitReg >= 0)
            {
                int limitHitCoveredPredicate = b.MakeLabel();
                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitCoveredPredicate);
                b.ResolveLabel(coveredPredicateSkip);
                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, indexLoopTop);
                b.ResolveLabel(indexExitLabel);
                b.ResolveLabel(limitHitCoveredPredicate);
            }
            else
            {
                b.ResolveLabel(coveredPredicateSkip);
                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, indexLoopTop);
                b.ResolveLabel(indexExitLabel);
            }

            EmitLegacyResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
            return true;
        }

        int indexSkipLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, tableCursor, indexSkipLabel, EnsureIndexRowidReg());

        int skipLabel = -1;
        Dictionary<(int Cursor, int Column), int>? predicateColumnRegs = null;
        if (sel.Where != null)
        {
            skipLabel = b.MakeLabel();
            predicateColumnRegs = new Dictionary<(int Cursor, int Column), int>(4);
            if (!ExprCompiler.TryEmitJumpIfFalse(sel.Where, skipLabel, ctx, predicateColumnRegs))
            {
                predicateColumnRegs = null;
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Where, condReg, ctx);
                b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            }
        }

        if (!hasOrderBy || canUseIndexOrder)
        {
            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                if (skipLabel < 0) skipLabel = b.MakeLabel();
                b.AddOp2(Opcode.Goto, 0, skipLabel);
                b.ResolveLabel(dontSkip);
            }

            int baseReg = ctx.AllocTemp(Math.Max(nCols, 1));
            var projectionColumnRegs = predicateColumnRegs ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nCols));
            for (int i = 0; i < nCols; i++)
            {
                if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, baseReg + i, ctx, projectionColumnRegs))
                    ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, baseReg + i, ctx, projectionColumnRegs);
            }
            b.AddOp2(Opcode.ResultRow, baseReg, nCols);

            if (limitReg >= 0)
            {
                int limitHitLabel = b.MakeLabel();
                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                if (skipLabel != -1) b.ResolveLabel(skipLabel);
                b.ResolveLabel(indexSkipLabel);
                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, indexLoopTop);
                b.ResolveLabel(indexExitLabel);
                b.ResolveLabel(limitHitLabel);
            }
            else
            {
                if (skipLabel != -1) b.ResolveLabel(skipLabel);
                b.ResolveLabel(indexSkipLabel);
                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, indexLoopTop);
                b.ResolveLabel(indexExitLabel);
            }

            EmitLegacyResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
            return true;
        }

        for (int k = 0; k < orderByCount; k++)
            ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
        for (int k = 0; k < nCols; k++)
            ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + orderByCount + k, ctx);
        b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, orderByCount + nCols);

        if (skipLabel != -1) b.ResolveLabel(skipLabel);
        b.ResolveLabel(indexSkipLabel);
        b.AddOp2(Opcode.Next, indexCursor, indexLoopTop);
        b.ResolveLabel(indexExitLabel);

        b.AddOp1(Opcode.SorterSort, sorterCursor);
        int drainEndLabel = b.MakeLabel();
        int drainBase = ctx.AllocTemp(Math.Max(nCols, 1));
        b.AddOp2(Opcode.Rewind, sorterCursor, drainEndLabel);
        int drainLoopTop = b.Vdbe.NOp;

        if (offsetReg >= 0)
        {
            int dontSkipDrain = b.MakeLabel();
            int skipDrain = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipDrain);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            b.AddOp2(Opcode.Goto, 0, skipDrain);
            b.ResolveLabel(dontSkipDrain);
            b.AddOp3(Opcode.SorterData, sorterCursor, drainBase, nCols);
            b.AddOp2(Opcode.ResultRow, drainBase, nCols);
            if (limitReg >= 0)
            {
                int limitHitDrain = b.MakeLabel();
                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitDrain);
                b.ResolveLabel(skipDrain);
                b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop);
                b.ResolveLabel(drainEndLabel);
                b.ResolveLabel(limitHitDrain);
            }
            else
            {
                b.ResolveLabel(skipDrain);
                b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop);
                b.ResolveLabel(drainEndLabel);
            }
        }
        else
        {
            b.AddOp3(Opcode.SorterData, sorterCursor, drainBase, nCols);
            b.AddOp2(Opcode.ResultRow, drainBase, nCols);
            if (limitReg >= 0)
            {
                int limitHitDrain = b.MakeLabel();
                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitDrain);
                b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop);
                b.ResolveLabel(drainEndLabel);
                b.ResolveLabel(limitHitDrain);
            }
            else
            {
                b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop);
                b.ResolveLabel(drainEndLabel);
            }
        }

        EmitLegacyResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
        return true;
    }

    private static void EmitLegacyResultMetadata(
        IReadOnlyList<ResultColumn> resultExprs,
        int columnCount,
        int limitReg,
        int limitZeroLabel,
        VdbeBuilder b)
    {
        if (limitReg >= 0)
            b.ResolveLabel(limitZeroLabel);

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(columnCount);
        for (int i = 0; i < columnCount; i++)
        {
            string columnName = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, columnName);
        }
    }
}
