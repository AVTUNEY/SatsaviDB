using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalSelectCodegenContext
    {
        public PhysicalSelectCodegenContext(
            Select select,
            PhysicalResultShape resultShape,
            QueryPlan accessPath,
            TableInfo table,
            DatabaseSchema schema,
            CompileContext compile,
            VdbeBuilder builder,
            int cursorCount,
            int tableCursor,
            int limitReg,
            int offsetReg,
            int limitZeroLabel,
            bool hasOrderBy,
            int orderByCount,
            int sortBase,
            int sorterCursor)
        {
            Select = select;
            ResultShape = resultShape;
            AccessPath = accessPath;
            Table = table;
            Schema = schema;
            Compile = compile;
            Builder = builder;
            CursorCount = cursorCount;
            TableCursor = tableCursor;
            LimitReg = limitReg;
            OffsetReg = offsetReg;
            LimitZeroLabel = limitZeroLabel;
            HasOrderBy = hasOrderBy;
            OrderByCount = orderByCount;
            SortBase = sortBase;
            SorterCursor = sorterCursor;
        }

        public Select Select { get; }
        public PhysicalResultShape ResultShape { get; }
        public QueryPlan AccessPath { get; }
        public TableInfo Table { get; }
        public DatabaseSchema Schema { get; }
        public CompileContext Compile { get; }
        public VdbeBuilder Builder { get; }
        public int CursorCount { get; set; }
        public int TableCursor { get; }
        public int LimitReg { get; }
        public int OffsetReg { get; }
        public int LimitZeroLabel { get; }
        public bool HasOrderBy { get; }
        public int OrderByCount { get; }
        public int SortBase { get; }
        public int SorterCursor { get; }
    }

    private static bool TryCompilePhysicalIndexAccess(
        PhysicalSelectCodegenContext codegen)
    {
        var sel = codegen.Select;
        var resultShape = codegen.ResultShape;
        var qplan = codegen.AccessPath;
        var table = codegen.Table;
        var schema = codegen.Schema;
        var ctx = codegen.Compile;
        var b = codegen.Builder;
        int tableCursor = codegen.TableCursor;
        int limitReg = codegen.LimitReg;
        int offsetReg = codegen.OffsetReg;
        int limitZeroLabel = codegen.LimitZeroLabel;
        bool hasOrderBy = codegen.HasOrderBy;
        int orderByCount = codegen.OrderByCount;
        int sortBase = codegen.SortBase;
        int sorterCursor = codegen.SorterCursor;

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

        int indexCursor = codegen.CursorCount++;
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
            for (int i = 0; i < indexKeyCols; i++)
                b.AddOp2(Opcode.IsNull, keyReg + i, indexExitLabel);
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

            EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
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

            EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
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
                if (skipLabel == -1) skipLabel = b.MakeLabel();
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

            EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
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

        EmitPhysicalSorterDrain(sorterCursor, nCols, ctx, b, limitReg, offsetReg);

        EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
        return true;
    }

    private static bool TryCompilePhysicalIndexMultiPoint(
        PhysicalSelectCodegenContext codegen)
    {
        var sel = codegen.Select;
        var resultShape = codegen.ResultShape;
        var qplan = codegen.AccessPath;
        var table = codegen.Table;
        var schema = codegen.Schema;
        var ctx = codegen.Compile;
        var b = codegen.Builder;
        int tableCursor = codegen.TableCursor;
        int limitReg = codegen.LimitReg;
        int offsetReg = codegen.OffsetReg;
        int limitZeroLabel = codegen.LimitZeroLabel;
        bool hasOrderBy = codegen.HasOrderBy;
        int orderByCount = codegen.OrderByCount;
        int sortBase = codegen.SortBase;
        int sorterCursor = codegen.SorterCursor;

        if (qplan.Type != QueryPlan.PlanType.IndexMultiPoint || qplan.InValues == null)
            return false;

        var index = schema.FindIndex(qplan.IndexName!);
        if (index == null)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        int indexCursor = codegen.CursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, qplan.IndexName!);

        int keyColumnCount = 1;
        int keyReg = ctx.AllocTemp(keyColumnCount);
        int indexRowidReg = ctx.AllocTemp();

        int earlyExitLabel = limitReg >= 0 ? b.MakeLabel() : -1;
        bool canUseCoveredIndex =
            qplan.RemainingTerms.Count == 0 &&
            (!hasOrderBy || TryOrderLiteralInValuesForIndexOrder(
                index,
                table,
                sel.OrderBy,
                qplan.InValues,
                sel.WithTies,
                sel.Distinct,
                out _)) &&
            CanUseCoveredIndexResult(index, table, resultExprs, ctx);

        List<Expr>? orderedInValues = null;
        bool canStreamOrdered = hasOrderBy && TryOrderLiteralInValuesForIndexOrder(
            index,
            table,
            sel.OrderBy,
            qplan.InValues,
            sel.WithTies,
            sel.Distinct,
            out orderedInValues);
        var inValuesToScan = orderedInValues ?? qplan.InValues;

        foreach (var valueExpr in inValuesToScan)
        {
            int nextValueLabel = b.MakeLabel();

            ExprCompiler.Compile(valueExpr, keyReg, ctx);
            b.AddOp2(Opcode.IsNull, keyReg, nextValueLabel);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, nextValueLabel, keyReg, keyColumnCount);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, indexCursor, nextValueLabel, keyReg, keyColumnCount);

            b.AddOp2(Opcode.IdxRowid, indexCursor, indexRowidReg);

            if (canUseCoveredIndex)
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

                int coveredBaseReg = ctx.AllocTemp(Math.Max(nCols, 1));
                TryEmitCoveredIndexResult(
                    index,
                    table,
                    resultExprs,
                    indexCursor,
                    indexRowidReg,
                    coveredBaseReg,
                    ctx,
                    b);
                b.AddOp2(Opcode.ResultRow, coveredBaseReg, nCols);

                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, earlyExitLabel);

                if (coveredSkipLabel != -1) b.ResolveLabel(coveredSkipLabel);
                b.AddOp2(Opcode.Next, indexCursor, loopTop);
                b.ResolveLabel(nextValueLabel);
                continue;
            }

            int indexSkipLabel = b.MakeLabel();
            b.AddOp3(Opcode.NotExists, tableCursor, indexSkipLabel, indexRowidReg);

            int skipLabel = -1;
            if (sel.Where != null && qplan.RemainingTerms.Count > 0)
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Where, condReg, ctx);
                skipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            }

            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                if (skipLabel == -1) skipLabel = b.MakeLabel();
                b.AddOp2(Opcode.Goto, 0, skipLabel);
                b.ResolveLabel(dontSkip);
            }

            if (!hasOrderBy || canStreamOrdered)
            {
                int baseReg = ctx.AllocTemp(Math.Max(nCols, 1));
                for (int i = 0; i < nCols; i++)
                    ExprCompiler.Compile(resultExprs[i].Expression!, baseReg + i, ctx);
                b.AddOp2(Opcode.ResultRow, baseReg, nCols);

                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, earlyExitLabel);
            }
            else
            {
                for (int k = 0; k < orderByCount; k++)
                    ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                for (int k = 0; k < nCols; k++)
                    ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + orderByCount + k, ctx);
                b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, orderByCount + nCols);
            }

            if (skipLabel != -1) b.ResolveLabel(skipLabel);
            b.ResolveLabel(indexSkipLabel);
            b.AddOp2(Opcode.Next, indexCursor, loopTop);
            b.ResolveLabel(nextValueLabel);
        }

        if (earlyExitLabel != -1)
            b.ResolveLabel(earlyExitLabel);

        if (!hasOrderBy || canStreamOrdered)
        {
            EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
            return true;
        }

        EmitPhysicalSorterDrain(sorterCursor, nCols, ctx, b, limitReg, offsetReg: -1);

        EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
        return true;
    }

    private static bool TryCompilePhysicalIndexLikePrefixRange(
        PhysicalSelectCodegenContext codegen)
    {
        var sel = codegen.Select;
        var resultShape = codegen.ResultShape;
        var qplan = codegen.AccessPath;
        var schema = codegen.Schema;
        var ctx = codegen.Compile;
        var b = codegen.Builder;
        int tableCursor = codegen.TableCursor;
        int limitReg = codegen.LimitReg;
        int offsetReg = codegen.OffsetReg;
        int limitZeroLabel = codegen.LimitZeroLabel;

        if (qplan.Type != QueryPlan.PlanType.IndexLikePrefixRange || qplan.LikePrefixes == null)
            return false;

        var index = schema.FindIndex(qplan.IndexName!);
        if (index == null)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        int indexCursor = codegen.CursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, qplan.IndexName!);

        int keyReg = ctx.AllocTemp();
        int upperReg = ctx.AllocTemp();
        int indexRowidReg = ctx.AllocTemp();
        int earlyExitLabel = limitReg >= 0 ? b.MakeLabel() : -1;

        foreach (var likePrefix in qplan.LikePrefixes)
        {
            string? upperPrefix = IncrementString(likePrefix);
            if (upperPrefix == null)
                continue;

            int nextPrefixLabel = b.MakeLabel();
            b.AddOp4Str(Opcode.String8, 0, keyReg, 0, likePrefix);
            b.AddOp4Str(Opcode.String8, 0, upperReg, 0, upperPrefix);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, nextPrefixLabel, keyReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGE, indexCursor, nextPrefixLabel, upperReg, 1);
            b.AddOp2(Opcode.IdxRowid, indexCursor, indexRowidReg);

            int indexSkipLabel = b.MakeLabel();
            b.AddOp3(Opcode.NotExists, tableCursor, indexSkipLabel, indexRowidReg);

            int skipLabel = -1;
            if (sel.Where != null && qplan.RemainingTerms.Count > 0)
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Where, condReg, ctx);
                skipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            }

            if (offsetReg >= 0)
            {
                int dontSkip = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                if (skipLabel == -1) skipLabel = b.MakeLabel();
                b.AddOp2(Opcode.Goto, 0, skipLabel);
                b.ResolveLabel(dontSkip);
            }

            int baseReg = ctx.AllocTemp(Math.Max(nCols, 1));
            for (int i = 0; i < nCols; i++)
                ExprCompiler.Compile(resultExprs[i].Expression!, baseReg + i, ctx);
            b.AddOp2(Opcode.ResultRow, baseReg, nCols);

            if (limitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, limitReg, earlyExitLabel);

            if (skipLabel != -1) b.ResolveLabel(skipLabel);
            b.ResolveLabel(indexSkipLabel);
            b.AddOp2(Opcode.Next, indexCursor, loopTop);
            b.ResolveLabel(nextPrefixLabel);
        }

        if (earlyExitLabel != -1)
            b.ResolveLabel(earlyExitLabel);

        EmitPhysicalResultMetadata(resultExprs, nCols, limitReg, limitZeroLabel, b);
        return true;
    }

    private static void EmitPhysicalSorterDrain(
        int sorterCursor,
        int columnCount,
        CompileContext ctx,
        VdbeBuilder b,
        int limitReg,
        int offsetReg)
    {
        b.AddOp1(Opcode.SorterSort, sorterCursor);
        int drainEndLabel = b.MakeLabel();
        int drainBase = ctx.AllocTemp(Math.Max(columnCount, 1));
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
            b.AddOp3(Opcode.SorterData, sorterCursor, drainBase, columnCount);
            b.AddOp2(Opcode.ResultRow, drainBase, columnCount);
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
            return;
        }

        b.AddOp3(Opcode.SorterData, sorterCursor, drainBase, columnCount);
        b.AddOp2(Opcode.ResultRow, drainBase, columnCount);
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

    private static void EmitPhysicalResultMetadata(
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
