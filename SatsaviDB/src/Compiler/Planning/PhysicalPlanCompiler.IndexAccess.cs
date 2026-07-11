using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed class IndexAccessEmitter
    {
        private readonly PhysicalCompileSession _session;

        public IndexAccessEmitter(PhysicalCompileSession session)
        {
            _session = session;
        }

        private VdbeBuilder Builder => _session.Builder;

        public void EmitIndexSeekProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort,
            bool reverseEqualityPrefixScan)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            if (reverseEqualityPrefixScan)
                needsSort = false;
            bool covering = new CoveringIndexOpener(_session).OpenForProjection(
                select, table, projectedColumns, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);

            int loopTop = EmitIndexEqualityPosition(accessPath, indexCursor, ctx, Builder, endLabel, reverseEqualityPrefixScan);

            int skipRowLabel = Builder.MakeLabel();
            if (!covering)
            {
                int rowidReg = ctx.AllocTemp();
                Builder.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                Builder.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
            }

            if (select.Where != null &&
                (!covering ||
                 !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, Builder, skipRowLabel)))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(select.Where, condReg, ctx);
                Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
            }

            EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, tableCursor, sort, Builder, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, Builder, endLabel);
            Builder.ResolveLabel(skipRowLabel);
            Builder.AddOp2(reverseEqualityPrefixScan ? Opcode.Prev : Opcode.Next, indexCursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }

        public void EmitIndexScanProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForProjection(
                select, table, projectedColumns, accessPath, tableCursor, indexCursor, out var ctx, out _);

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);
            Builder.AddOp2(Opcode.Rewind, indexCursor, endLabel);
            int loopTop = Builder.Vdbe.NOp;

            int skipRowLabel = Builder.MakeLabel();
            if (!covering)
            {
                int rowidReg = ctx.AllocTemp();
                Builder.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                Builder.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
            }

            EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, tableCursor, sort, Builder, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, Builder, endLabel);
            Builder.ResolveLabel(skipRowLabel);
            Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }

        public void EmitIndexMultiPointProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForProjection(
                select, table, projectedColumns, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);
            int keyReg = ctx.AllocTemp();
            int rowidReg = covering ? -1 : ctx.AllocTemp();

            foreach (var valueExpr in accessPath.InValues!)
            {
                int nextValueLabel = Builder.MakeLabel();
                ExprCompiler.Compile(valueExpr, keyReg, ctx);
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, nextValueLabel, keyReg, 1);

                int loopTop = Builder.Vdbe.NOp;
                Builder.AddOp4Int(Opcode.IdxGT, indexCursor, nextValueLabel, keyReg, 1);

                int skipRowLabel = Builder.MakeLabel();
                if (!covering)
                {
                    Builder.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                    Builder.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
                }

                if (select.Where != null &&
                    accessPath.RemainingTerms.Count > 0 &&
                    (!covering ||
                     !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, Builder, skipRowLabel)))
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(select.Where, condReg, ctx);
                    Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
                }

                EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
                EmitOutputColumns(select, projectedColumns, tableCursor, sort, Builder, ctx, skipRowLabel);
                EmitLimitAfterRow(limit, sort, Builder, endLabel);
                Builder.ResolveLabel(skipRowLabel);
                Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
                Builder.ResolveLabel(nextValueLabel);
            }

            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }

        public void EmitIndexLikePrefixRangeProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForProjection(
                select, table, projectedColumns, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);
            int lowerReg = ctx.AllocTemp();
            int upperReg = ctx.AllocTemp();
            int rowidReg = covering ? -1 : ctx.AllocTemp();

            foreach (var prefix in accessPath.LikePrefixes!)
            {
                string? upperPrefix = IncrementString(prefix);
                if (upperPrefix == null)
                    continue;

                int nextPrefixLabel = Builder.MakeLabel();
                Builder.AddOp4Str(Opcode.String8, 0, lowerReg, 0, prefix);
                Builder.AddOp4Str(Opcode.String8, 0, upperReg, 0, upperPrefix);
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, nextPrefixLabel, lowerReg, 1);

                int loopTop = Builder.Vdbe.NOp;
                Builder.AddOp4Int(Opcode.IdxGE, indexCursor, nextPrefixLabel, upperReg, 1);

                int skipRowLabel = Builder.MakeLabel();
                if (!covering)
                {
                    Builder.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                    Builder.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
                }

                if (select.Where != null &&
                    accessPath.RemainingTerms.Count > 0 &&
                    (!covering ||
                     !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, Builder, skipRowLabel)))
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(select.Where, condReg, ctx);
                    Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
                }

                EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
                EmitOutputColumns(select, projectedColumns, tableCursor, sort, Builder, ctx, skipRowLabel);
                EmitLimitAfterRow(limit, sort, Builder, endLabel);
                Builder.ResolveLabel(skipRowLabel);
                Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
                Builder.ResolveLabel(nextPrefixLabel);
            }

            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }

        public void EmitIndexRangeProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            var index = _session.Schema.FindIndex(accessPath.IndexName!);
            bool reverseRangeScan = needsSort &&
                index != null &&
                CanUseReverseIndexRangeOrder(select, table, index, accessPath);
            if (reverseRangeScan)
                needsSort = false;

            bool covering = new CoveringIndexOpener(_session).OpenForProjection(
                select, table, projectedColumns, accessPath, tableCursor, indexCursor, out var ctx, out index);

            int endLabel = Builder.MakeLabel();
            var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, Builder);
            var limit = EmitLimitSetup(select, ctx, Builder, endLabel);
            int loopTop = EmitIndexRangePosition(accessPath, indexCursor, ctx, Builder, endLabel, reverseRangeScan);

            int skipRowLabel = Builder.MakeLabel();
            if (!covering)
            {
                int rowidReg = ctx.AllocTemp();
                Builder.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                Builder.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
            }

            bool skipCoveredLikePredicate = IsSingleLikePrefixPredicateCoveredByRange(select.Where, accessPath);
            if (select.Where != null &&
                !skipCoveredLikePredicate &&
                (!covering ||
                 !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, Builder, skipRowLabel)))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(select.Where, condReg, ctx);
                Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
            }

            EmitLimitBeforeRow(limit, sort, Builder, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, tableCursor, sort, Builder, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, Builder, endLabel);
            Builder.ResolveLabel(skipRowLabel);
            Builder.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitSortDrain(sort, projectedColumns.Count, limit, Builder);
            Builder.AddOp0(Opcode.Halt);

            SetColumnNames(select, projectedColumns, Builder);
        }
    }

    private static void CompileIndexEqualityKey(QueryPlan accessPath, int destReg, CompileContext ctx)
    {
        if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
        {
            int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
            CompileIndexPrefix(accessPath, destReg, ctx);
            ctx.Builder.AddOp2(Opcode.Null, 0, destReg + prefixKeyCols);
        }
        else if (accessPath.IndexPrefixTerms is { Count: > 0 })
        {
            CompileIndexPrefix(accessPath, destReg, ctx);
        }
        else
        {
            ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, destReg, ctx);
        }
    }

    private static void CompileIndexPrefix(QueryPlan accessPath, int destReg, CompileContext ctx)
    {
        if (accessPath.IndexPrefixTerms == null)
            return;

        for (int i = 0; i < accessPath.IndexPrefixTerms.Count; i++)
            ExprCompiler.Compile(accessPath.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
    }

    private static int EmitIndexEqualityPosition(
        QueryPlan accessPath,
        int indexCursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseEqualityPrefixScan = false)
    {
        int keyCols = IndexSeekKeyColumnCount(accessPath);
        int keyReg = ctx.AllocTemp(keyCols);
        if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
        {
            CompileIndexEqualityKey(accessPath, keyReg, ctx);
            b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        }
        else
        {
            CompileIndexEqualityKey(accessPath, keyReg, ctx);
            b.AddOp4Int(reverseEqualityPrefixScan ? Opcode.SeekLE : Opcode.SeekGE, indexCursor, endLabel, keyReg, keyCols);
        }

        int loopTop = b.Vdbe.NOp;
        b.AddOp4Int(reverseEqualityPrefixScan ? Opcode.IdxLT : Opcode.IdxGT, indexCursor, endLabel, keyReg, keyCols);
        return loopTop;
    }

    private static int IndexSeekKeyColumnCount(QueryPlan accessPath)
    {
        int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
            return prefixKeyCols + 1;

        return accessPath.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
            ? prefixKeyCols
            : prefixKeyCols + 1;
    }

    private static int EmitIndexRangePosition(
        QueryPlan accessPath,
        int indexCursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseRangeScan = false)
    {
        int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        int keyCols = prefixKeyCols + 1;
        int keyReg = ctx.AllocTemp(keyCols);

        if (reverseRangeScan)
        {
            if (accessPath.UpperBound != null)
            {
                CompileIndexPrefix(accessPath, keyReg, ctx);
                ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
                var seekOp = accessPath.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT;
                b.AddOp4Int(seekOp, indexCursor, endLabel, keyReg, keyCols);
            }
            else
            {
                b.AddOp2(Opcode.Last, indexCursor, endLabel);
            }

            int reverseLoopTop = b.Vdbe.NOp;
            if (accessPath.LowerBound != null)
            {
                int lowerReg = ctx.AllocTemp(keyCols);
                CompileIndexPrefix(accessPath, lowerReg, ctx);
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg + prefixKeyCols, ctx);
                var stopOp = accessPath.LowerOp == ">=" ? Opcode.IdxLT : Opcode.IdxLE;
                b.AddOp4Int(stopOp, indexCursor, endLabel, lowerReg, keyCols);
            }

            return reverseLoopTop;
        }

        if (accessPath.LowerBound != null)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
            var seekOp = accessPath.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
            b.AddOp4Int(seekOp, indexCursor, endLabel, keyReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, endLabel, keyReg, prefixKeyCols);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        }

        int loopTop = b.Vdbe.NOp;
        if (accessPath.UpperBound != null)
        {
            int upperReg = ctx.AllocTemp(keyCols);
            CompileIndexPrefix(accessPath, upperReg, ctx);
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg + prefixKeyCols, ctx);
            var stopOp = accessPath.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
            b.AddOp4Int(stopOp, indexCursor, endLabel, upperReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            int prefixStopReg = ctx.AllocTemp(prefixKeyCols);
            CompileIndexPrefix(accessPath, prefixStopReg, ctx);
            b.AddOp4Int(Opcode.IdxGT, indexCursor, endLabel, prefixStopReg, prefixKeyCols);
        }

        return loopTop;
    }

    private static string? IncrementString(string s)
    {
        if (s.Length == 0)
            return null;

        var chars = s.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i]++;
                return new string(chars, 0, i + 1);
            }
        }

        return null;
    }
}
