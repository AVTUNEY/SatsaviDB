using System;
using SatsaviDB.Functions;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed class FilteredAggregateEmitter
    {
        private readonly PhysicalCompileSession _session;

        public FilteredAggregateEmitter(PhysicalCompileSession session)
        {
            _session = session;
        }

        private VdbeBuilder Builder => _session.Builder;

        public void Emit(
            Select select,
            TableInfo table,
            PhysicalPlanNode accessNode,
            AccessKind accessKind)
        {
            switch (accessKind)
            {
                case AccessKind.TableScan:
                    EmitTableScan(select, table);
                    break;
                case AccessKind.RowidSeek:
                    if (accessNode.AccessPath?.EqualityTerm == null)
                        return;
                    EmitRowidSeek(select, table, accessNode.AccessPath);
                    break;
                case AccessKind.RowidRangeScan:
                    if (accessNode.AccessPath == null)
                        return;
                    EmitRowidRange(select, table, accessNode.AccessPath);
                    break;
                case AccessKind.IndexSeek:
                    if (accessNode.AccessPath == null)
                        return;
                    EmitIndexSeek(select, table, accessNode.AccessPath);
                    break;
                case AccessKind.IndexRangeScan:
                    if (accessNode.AccessPath == null)
                        return;
                    EmitIndexRange(select, table, accessNode.AccessPath);
                    break;
                case AccessKind.IndexScan:
                    if (accessNode.AccessPath?.IndexName == null)
                        return;
                    EmitIndexScan(select, table, accessNode.AccessPath);
                    break;
                case AccessKind.IndexMultiPointScan:
                    if (accessNode.AccessPath == null)
                        return;
                    EmitIndexMultiPoint(select, table, accessNode.AccessPath);
                    break;
                case AccessKind.IndexLikePrefixRangeScan:
                    if (accessNode.AccessPath == null)
                        return;
                    EmitIndexLikePrefixRange(select, table, accessNode.AccessPath);
                    break;
            }
        }

        public bool TryEmitIndexedCountStar(
            Select select,
            TableInfo table,
            PhysicalPlanNode accessNode,
            AccessKind accessKind)
        {
            if (accessKind == AccessKind.TableScan &&
                TryBuildInt64CountSpec(select, table, out var tableSpec))
            {
                EmitProgramHeader(Builder);
                const int filteredTableCursor = 0;
                _session.OpenReadTable(table, filteredTableCursor);
                int resultReg = Builder.AllocReg(1);
                Builder.AddOp4(Opcode.TableAgg, filteredTableCursor, resultReg, 1,
                    new P4Union { P = tableSpec }, P4Type.TableAggSpec);
                Builder.AddOp2(Opcode.ResultRow, resultReg, 1);
                Builder.AddOp0(Opcode.Halt);
                Builder.SetNumCols(1);
                Builder.SetColName(0, 0, select.Columns[0].Alias ?? "COUNT(*)");
                return true;
            }

            if (accessKind is not (AccessKind.IndexSeek or AccessKind.IndexRangeScan) ||
                accessNode.AccessPath is not { } accessPath ||
                accessPath.IndexName == null ||
                !OnlyParameterRangeBoundsRemain(accessPath) ||
                !WhereFullyCoveredByAccessPath(select.Where, accessPath) ||
                _session.Schema.FindIndex(accessPath.IndexName) is not { } countIndex)
            {
                return false;
            }

            string? keyAffinity = accessPath.RemainingTerms.Count > 0
                ? IndexKeyAffinity(countIndex, table, IndexSeekKeyColumnCount(accessPath))
                : null;
            if (keyAffinity != null && keyAffinity.Trim((char)Affinity.Numeric).Length != 0)
                return false;

            int rangeColumn = accessPath.IndexPrefixTerms?.Count ?? 0;
            if (accessPath.Type == QueryPlan.PlanType.IndexRange &&
                rangeColumn < countIndex.Descending.Count && countIndex.Descending[rangeColumn])
            {
                return false;
            }

            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            _session.OpenReadIndex(accessPath.IndexName, indexCursor);

            var ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            int countReg = ctx.AllocTemp();
            Builder.AddOp2(Opcode.Integer, 0, countReg);

            int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
            int keyCols = IndexSeekKeyColumnCount(accessPath);
            int keyReg = ctx.AllocTemp(keyCols);
            int exitLabel = Builder.MakeLabel();

            if (accessPath.Type == QueryPlan.PlanType.IndexEquality)
            {
                CompileIndexEqualityKey(accessPath, keyReg, ctx);
                EmitJumpIfAnyNull(keyReg, keyCols, exitLabel);
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, keyCols);
            }
            else if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
            {
                CompileIndexEqualityKey(accessPath, keyReg, ctx);
                EmitJumpIfAnyNull(keyReg, prefixKeyCols, exitLabel);
                Builder.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
            }
            else if (accessPath.LowerBound != null)
            {
                CompileIndexPrefix(accessPath, keyReg, ctx);
                EmitJumpIfAnyNull(keyReg, prefixKeyCols, exitLabel);
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
                if (keyAffinity != null)
                {
                    Builder.AddOp4Str(Opcode.Affinity, keyReg, keyCols, 0, keyAffinity);
                    Builder.AddOp2(Opcode.IsNull, keyReg + prefixKeyCols, exitLabel);
                }
                var seekOp = accessPath.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                Builder.AddOp4Int(seekOp, indexCursor, exitLabel, keyReg, keyCols);
            }
            else if (prefixKeyCols > 0)
            {
                CompileIndexPrefix(accessPath, keyReg, ctx);
                EmitJumpIfAnyNull(keyReg, prefixKeyCols, exitLabel);
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, prefixKeyCols);
            }
            else
            {
                Builder.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
            }

            var stopSpec = BuildIndexCountRangeStopSpec(accessPath, keyReg, keyCols, prefixKeyCols, ctx);
            if (keyAffinity != null)
            {
                Builder.AddOp4Str(Opcode.Affinity, stopSpec[0], stopSpec[1], 0, keyAffinity);
                Builder.AddOp2(Opcode.IsNull, stopSpec[0] + prefixKeyCols, exitLabel);
            }
            Builder.AddOp4(Opcode.IndexCountRange, indexCursor, countReg, 0,
                new P4Union { Ai = stopSpec },
                P4Type.IntArray);

            Builder.ResolveLabel(exitLabel);
            Builder.AddOp2(Opcode.ResultRow, countReg, 1);
            Builder.AddOp0(Opcode.Halt);
            Builder.SetNumCols(1);
            Builder.SetColName(0, 0, select.Columns[0].Alias ?? "COUNT(*)");
            return true;
        }

        private static bool OnlyParameterRangeBoundsRemain(QueryPlan accessPath)
        {
            if (accessPath.RemainingTerms.Count == 0)
                return true;
            if (accessPath.Type != QueryPlan.PlanType.IndexRange ||
                accessPath.LowerBound is not { } lower ||
                accessPath.UpperBound is not { } upper ||
                lower.ValueExpr.Kind != ExprKind.Variable ||
                upper.ValueExpr.Kind != ExprKind.Variable ||
                lower.ValueExpr.Collation != null ||
                upper.ValueExpr.Collation != null)
            {
                return false;
            }

            foreach (var term in accessPath.RemainingTerms)
            {
                if (!SameTerm(term, lower) && !SameTerm(term, upper))
                    return false;
            }
            return true;
        }

        private static bool WhereFullyCoveredByAccessPath(Expr? where, QueryPlan accessPath)
        {
            var conjuncts = new List<Expr>();
            CollectConjuncts(where, conjuncts);
            foreach (var conjunct in conjuncts)
            {
                var terms = QueryPlanningHelpers.CollectWhereTerms(conjunct);
                if (terms.Count != 1 || !IsAccessPathTerm(terms[0], accessPath))
                    return false;
            }
            return true;
        }

        private static void CollectConjuncts(Expr? expr, List<Expr> conjuncts)
        {
            if (expr == null)
                return;
            if (expr.Kind == ExprKind.Binary && string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
                expr.Args is { Count: 2 })
            {
                CollectConjuncts(expr.Args[0], conjuncts);
                CollectConjuncts(expr.Args[1], conjuncts);
                return;
            }
            conjuncts.Add(expr);
        }

        private static bool IsAccessPathTerm(WhereTerm term, QueryPlan accessPath)
        {
            foreach (var used in accessPath.UsedTerms)
                if (SameWhereTerm(term, used))
                    return true;
            foreach (var remaining in accessPath.RemainingTerms)
                if (SameWhereTerm(term, remaining))
                    return true;
            return false;
        }

        private static bool SameWhereTerm(WhereTerm left, WhereTerm right)
            => string.Equals(left.ColName, right.ColName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.Op, right.Op, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(left.ExprSql ?? "", right.ExprSql ?? "", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(StatementSerializer.ExprToSql(left.ValueExpr), StatementSerializer.ExprToSql(right.ValueExpr),
                   StringComparison.OrdinalIgnoreCase);

        private static bool SameTerm(WhereTerm term, WhereTerm bound)
            => string.Equals(term.ColName, bound.ColName, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(term.Op, bound.Op, StringComparison.Ordinal) &&
               term.Reversed == bound.Reversed &&
               term.ExprSql == null && bound.ExprSql == null &&
               term.ValueExpr.Kind == ExprKind.Variable &&
               term.ValueExpr.VarNumber == bound.ValueExpr.VarNumber &&
               string.Equals(term.ValueExpr.VarName, bound.ValueExpr.VarName, StringComparison.Ordinal);

        private static string IndexKeyAffinity(IndexInfo index, TableInfo table, int keyCols)
        {
            var letters = new char[keyCols];
            for (int i = 0; i < keyCols; i++)
            {
                int column = i < index.ColumnIndexes.Count ? index.ColumnIndexes[i] : -1;
                letters[i] = column >= 0 && column < table.Columns.Count
                    ? (char)ExprCompiler.ColumnComparisonAffinity(table.Columns[column])
                    : (char)Affinity.Blob;
            }
            return new string(letters);
        }

        private static bool ColumnHoldsOnlyIntegers(TableInfo table, ColumnInfo column)
        {
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(column) && !table.WithoutRowid)
                return true;

            return table.IsStrict &&
                   (string.Equals(column.TypeName, "INTEGER", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(column.TypeName, "INT", StringComparison.OrdinalIgnoreCase));
        }

        private void EmitJumpIfAnyNull(int firstReg, int count, int label)
        {
            for (int i = 0; i < count; i++)
                Builder.AddOp2(Opcode.IsNull, firstReg + i, label);
        }

        private static bool TryBuildInt64CountSpec(
            Select select,
            TableInfo table,
            out TableAggSpec spec)
        {
            spec = null!;
            var terms = QueryPlanningHelpers.CollectWhereTerms(select.Where);
            if (terms.Count != 1 || terms[0].ValueExpr is not { Kind: ExprKind.Lit_Int } literal)
                return false;

            var term = terms[0];
            var column = table.FindColumn(term.ColName);
            if (column == null || !ColumnHoldsOnlyIntegers(table, column) || ExprCompiler.HasMissingFieldDefault(column))
                return false;

            string op = term.Reversed ? QueryPlanningHelpers.FlipOp(term.Op) : term.Op;
            TableAggFilterOp filterOp = op switch
            {
                "=" => TableAggFilterOp.Equal,
                "<" => TableAggFilterOp.Less,
                "<=" => TableAggFilterOp.LessOrEqual,
                ">" => TableAggFilterOp.Greater,
                ">=" => TableAggFilterOp.GreaterOrEqual,
                _ => TableAggFilterOp.None,
            };
            if (filterOp == TableAggFilterOp.None)
                return false;

            spec = new TableAggSpec
            {
                Functions =
                [
                    new TableAggFuncSpec
                    {
                        FastKind = SatsaviAggFastKind.Count,
                        ArgCount = 0,
                        ColumnIndex = -1,
                        ArgSlot = -1,
                        ResultColumnIndex = 0,
                    }
                ],
                ColumnIndexes = Array.Empty<int>(),
                FilterColumnIndex = column.Index,
                FilterOp = filterOp,
                FilterInt64 = literal.IntVal,
            };
            return true;
        }

        private void EmitTableScan(Select select, TableInfo table)
        {
            EmitProgramHeader(Builder);

            const int cursor = 0;
            _session.OpenReadTable(table, cursor);

            var ctx = _session.CreateSingleTableContext(select, table, cursor);
            int resultBase = Builder.AllocReg(select.Columns.Count);
            int endLabel = Builder.MakeLabel();
            Builder.AddOp2(Opcode.Rewind, cursor, endLabel);
            int loopTop = Builder.Vdbe.NOp;
            int skipRowLabel = Builder.MakeLabel();

            EmitCurrentRow(select, resultBase, ctx, skipRowLabel);
            Builder.AddOp2(Opcode.Next, cursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitFinal(select, resultBase);
        }

        private void EmitRowidSeek(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int cursor = 0;
            _session.OpenReadTable(table, cursor);

            var ctx = _session.CreateSingleTableContext(select, table, cursor);
            int rowidReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);

            int resultBase = Builder.AllocReg(select.Columns.Count);
            int endLabel = Builder.MakeLabel();
            Builder.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);

            int skipRowLabel = Builder.MakeLabel();
            EmitCurrentRow(select, resultBase, ctx, skipRowLabel);
            Builder.ResolveLabel(endLabel);
            EmitFinal(select, resultBase);
        }

        private void EmitRowidRange(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int cursor = 0;
            _session.OpenReadTable(table, cursor);

            var ctx = _session.CreateSingleTableContext(select, table, cursor);
            int resultBase = Builder.AllocReg(select.Columns.Count);
            int endLabel = Builder.MakeLabel();

            int loopTop = EmitRowidRangePosition(accessPath, cursor, ctx, Builder, endLabel);

            int skipRowLabel = Builder.MakeLabel();
            EmitCurrentRow(select, resultBase, ctx, skipRowLabel);
            Builder.AddOp2(Opcode.Next, cursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitFinal(select, resultBase);
        }

        private void EmitIndexSeek(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForFilteredAggregate(
                select, table, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int resultBase = Builder.AllocReg(select.Columns.Count);
            int endLabel = Builder.MakeLabel();

            int loopTop = EmitIndexEqualityPosition(accessPath, indexCursor, ctx, Builder, endLabel);
            EmitIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, covering);
            Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitFinal(select, resultBase);
        }

        private void EmitIndexScan(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForFilteredAggregate(
                select, table, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int resultBase = Builder.AllocReg(select.Columns.Count);
            int endLabel = Builder.MakeLabel();
            Builder.AddOp2(Opcode.Rewind, indexCursor, endLabel);
            int loopTop = Builder.Vdbe.NOp;
            EmitIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, covering);
            Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitFinal(select, resultBase);
        }

        private void EmitIndexMultiPoint(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForFilteredAggregate(
                select, table, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int resultBase = Builder.AllocReg(select.Columns.Count);
            int keyReg = ctx.AllocTemp();

            foreach (var valueExpr in accessPath.InValues!)
            {
                int nextValueLabel = Builder.MakeLabel();
                ExprCompiler.Compile(valueExpr, keyReg, ctx);
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, nextValueLabel, keyReg, 1);

                int loopTop = Builder.Vdbe.NOp;
                Builder.AddOp4Int(Opcode.IdxGT, indexCursor, nextValueLabel, keyReg, 1);
                EmitIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, covering);
                Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
                Builder.ResolveLabel(nextValueLabel);
            }

            EmitFinal(select, resultBase);
        }

        private void EmitIndexLikePrefixRange(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForFilteredAggregate(
                select, table, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int resultBase = Builder.AllocReg(select.Columns.Count);
            int lowerReg = ctx.AllocTemp();
            int upperReg = ctx.AllocTemp();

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
                EmitIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, covering);
                Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
                Builder.ResolveLabel(nextPrefixLabel);
            }

            EmitFinal(select, resultBase);
        }

        private void EmitIndexRange(Select select, TableInfo table, QueryPlan accessPath)
        {
            EmitProgramHeader(Builder);

            const int tableCursor = 0;
            const int indexCursor = 1;
            bool covering = new CoveringIndexOpener(_session).OpenForFilteredAggregate(
                select, table, accessPath, tableCursor, indexCursor, out var ctx, out var index);

            int resultBase = Builder.AllocReg(select.Columns.Count);
            int endLabel = Builder.MakeLabel();

            int loopTop = EmitIndexRangePosition(accessPath, index, indexCursor, ctx, Builder, endLabel);

            EmitIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, covering);
            Builder.AddOp2(Opcode.Next, indexCursor, loopTop);
            Builder.ResolveLabel(endLabel);
            EmitFinal(select, resultBase);
        }

        private void EmitIndexRow(
            Select select,
            TableInfo table,
            QueryPlan accessPath,
            IndexInfo? index,
            int tableCursor,
            int indexCursor,
            int resultBase,
            CompileContext ctx,
            bool covering)
        {
            int skipRowLabel = Builder.MakeLabel();
            if (!covering)
            {
                int rowidReg = ctx.AllocTemp();
                Builder.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                Builder.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
            }

            if (covering &&
                accessPath.Type == QueryPlan.PlanType.IndexLikePrefixRange &&
                TryEmitCoveredAggregateResidual(accessPath, index, table, indexCursor, Builder, skipRowLabel))
            {
                EmitSteps(select, resultBase, ctx);
                Builder.ResolveLabel(skipRowLabel);
                return;
            }

            EmitCurrentRow(select, resultBase, ctx, skipRowLabel);
        }

        private void EmitCurrentRow(
            Select select,
            int resultBase,
            CompileContext ctx,
            int skipRowLabel)
        {
            EmitWherePredicate(select, ctx, skipRowLabel);
            EmitSteps(select, resultBase, ctx);
            Builder.ResolveLabel(skipRowLabel);
        }

        private void EmitWherePredicate(
            Select select,
            CompileContext ctx,
            int skipRowLabel)
        {
            if (select.Where == null)
                return;

            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            Builder.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        private void EmitSteps(
            Select select,
            int resultBase,
            CompileContext ctx)
        {
            for (int i = 0; i < select.Columns.Count; i++)
            {
                var expr = select.Columns[i].Expression!;
                string functionName = expr.Name ?? "count";
                bool countStar = string.Equals(functionName, "COUNT", StringComparison.OrdinalIgnoreCase) &&
                    expr.Args is { Count: 1 } &&
                    expr.Args[0].Kind == ExprKind.Star;
                int argCount = countStar ? 0 : expr.Args?.Count ?? 0;
                int argBase = argCount > 0 ? ctx.AllocTemp(argCount) : 0;
                for (int arg = 0; arg < argCount; arg++)
                    ExprCompiler.Compile(expr.Args![arg], argBase + arg, ctx);

                Builder.AddOp4Str(Opcode.AggStep, argCount, argBase, resultBase + i, functionName);
            }
        }

        private void EmitFinal(Select select, int resultBase)
        {
            for (int i = 0; i < select.Columns.Count; i++)
            {
                var expr = select.Columns[i].Expression!;
                Builder.AddOp4Str(Opcode.AggFinal, resultBase + i, resultBase + i, 0, expr.Name ?? "count");
            }

            Builder.AddOp2(Opcode.ResultRow, resultBase, select.Columns.Count);
            Builder.AddOp0(Opcode.Halt);
            Builder.SetNumCols(select.Columns.Count);
            for (int i = 0; i < select.Columns.Count; i++)
                Builder.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
        }

        private static int[] BuildIndexCountRangeStopSpec(
            QueryPlan accessPath,
            int keyReg,
            int keyCols,
            int prefixKeyCols,
            CompileContext ctx)
        {
            int stopReg = -1;
            int stopCols = 0;
            int stopMode = 0;

            if (accessPath.Type is QueryPlan.PlanType.IndexEquality or QueryPlan.PlanType.IndexIsNull)
            {
                stopReg = keyReg;
                stopCols = keyCols;
                stopMode = 1;
            }
            else if (accessPath.UpperBound != null)
            {
                int upperReg = ctx.AllocTemp(keyCols);
                CompileIndexPrefix(accessPath, upperReg, ctx);
                ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg + prefixKeyCols, ctx);
                stopReg = upperReg;
                stopCols = keyCols;
                stopMode = accessPath.UpperOp == "<=" ? 1 : 2;
            }
            else if (prefixKeyCols > 0)
            {
                int prefixStopReg = ctx.AllocTemp(prefixKeyCols);
                CompileIndexPrefix(accessPath, prefixStopReg, ctx);
                stopReg = prefixStopReg;
                stopCols = prefixKeyCols;
                stopMode = 1;
            }

            return new[] { stopReg, stopCols, stopMode };
        }

        private static bool TryEmitCoveredAggregateResidual(
            QueryPlan accessPath,
            IndexInfo? index,
            TableInfo table,
            int indexCursor,
            VdbeBuilder b,
            int skipRowLabel)
        {
            if (accessPath.RemainingTerms.Count == 0)
                return true;

            return index != null &&
                CoveredResidualEmitter.TryEmit(accessPath.RemainingTerms, index, table, indexCursor, b, skipRowLabel);
        }
    }
}
