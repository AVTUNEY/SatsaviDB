using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed class AggregateEmitter
    {
        private readonly PhysicalCompileSession _session;

        public AggregateEmitter(PhysicalCompileSession session)
        {
            _session = session;
        }

        public void EmitCountStarAggregate(Select select, TableInfo table)
        {
            var b = _session.Builder;
            int initAddr = b.AddOp1(Opcode.Init, 0);
            b.JumpHere(initAddr);
            b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
            b.AddOp3(Opcode.Transaction, 0, 0, 0);

            const int tableCursor = 0;
            _session.OpenReadTable(table, tableCursor);

            int countCursor = tableCursor;
            var fullIndex = AggregatePlanner.FindFirstFullIndex(_session.Schema, table);
            if (fullIndex != null)
            {
                const int indexCursor = 1;
                countCursor = indexCursor;
                _session.OpenReadIndex(fullIndex.Name, indexCursor);
            }

            int resultReg = b.AllocReg(1);
            b.AddOp2(Opcode.Count, countCursor, resultReg);
            b.AddOp2(Opcode.ResultRow, resultReg, 1);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(1);
            b.SetColName(0, 0, select.Columns[0].Alias ?? "COUNT(*)");
        }

        public void EmitTableAggregate(Select select, TableInfo table, TableAggSpec spec)
        {
            var b = _session.Builder;
            int initAddr = b.AddOp1(Opcode.Init, 0);
            b.JumpHere(initAddr);
            b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
            b.AddOp3(Opcode.Transaction, 0, 0, 0);

            const int tableCursor = 0;
            _session.OpenReadTable(table, tableCursor);

            int resultBase = b.AllocReg(select.Columns.Count);
            b.AddOp4(Opcode.TableAgg, tableCursor, resultBase, select.Columns.Count,
                new P4Union { P = spec }, P4Type.TableAggSpec);
            b.AddOp2(Opcode.ResultRow, resultBase, select.Columns.Count);
            b.AddOp0(Opcode.Halt);

            b.SetNumCols(select.Columns.Count);
            for (int i = 0; i < select.Columns.Count; i++)
                b.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
        }

        public void EmitFilteredAggregate(
            Select select,
            TableInfo table,
            PhysicalPlanNode accessNode,
            AccessKind accessKind)
        {
            new FilteredAggregateEmitter(_session).Emit(select, table, accessNode, accessKind);
        }

        public bool TryEmitIndexedFilteredCountStarAggregate(
            Select select,
            TableInfo table,
            PhysicalPlanNode accessNode,
            AccessKind accessKind)
        {
            return new FilteredAggregateEmitter(_session).TryEmitIndexedCountStar(select, table, accessNode, accessKind);
        }
    }

    private static class AggregatePlanner
    {
        public static bool TryMatchCountStarAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode)
        {
            accessNode = null!;
            if (select.Where != null ||
                select.OrderBy is { Count: > 0 } ||
                select.Limit != null ||
                select.Offset != null ||
                !IsCountStarSelect(select))
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var aggregate = node.Children[0];
            if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
                aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
                aggregate.Children.Count != 1)
            {
                return false;
            }

            var child = aggregate.Children[0];
            if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
                return false;

            accessNode = child;
            return true;
        }

        public static bool TryMatchTableAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode)
        {
            accessNode = null!;
            if (select.Where != null ||
                select.OrderBy is { Count: > 0 } ||
                select.Limit != null ||
                select.Offset != null)
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var aggregate = node.Children[0];
            if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
                aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
                aggregate.Children.Count != 1)
            {
                return false;
            }

            var child = aggregate.Children[0];
            if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
                return false;

            accessNode = child;
            return true;
        }

        public static bool TryMatchFilteredAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode,
            out AccessKind accessKind)
        {
            accessNode = null!;
            accessKind = AccessKind.TableScan;
            if (select.Where == null ||
                select.OrderBy is { Count: > 0 } ||
                select.Limit != null ||
                select.Offset != null)
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var aggregate = node.Children[0];
            if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
                aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
                aggregate.Children.Count != 1)
            {
                return false;
            }

            var child = aggregate.Children[0];
            if (child.Kind == PhysicalPlanKind.Filter)
            {
                if (child.Children.Count != 1)
                    return false;

                child = child.Children[0];
            }

            return TryMatchAccessNode(child, out accessNode, out accessKind);
        }

        public static bool CanCompileProjection(Select select, TableInfo table)
        {
            var alias = select.From[0].Alias ?? select.From[0].TableName;
            foreach (var column in select.Columns)
            {
                var expr = column.Expression;
                if (expr?.Kind != ExprKind.Function ||
                    expr.Over != null ||
                    expr.Filter != null ||
                    expr.Distinct ||
                    ToFastAggregateKind(expr.Name) == SatsaviAggFastKind.None)
                {
                    return false;
                }

                if (expr.Args is { Count: 1 } && expr.Args[0].Kind == ExprKind.Star)
                {
                    if (!string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                if (expr.Args is not { Count: 1 } || expr.Args[0].Kind != ExprKind.Column)
                    return false;

                var colExpr = expr.Args[0];
                if (!string.IsNullOrEmpty(colExpr.TableName) &&
                    !string.Equals(colExpr.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (table.FindColumn(colExpr.Name ?? "") == null)
                    return false;
            }

            return true;
        }

        public static bool IsCountStarSelect(Select select)
        {
            if (select.Columns.Count != 1)
                return false;

            var column = select.Columns[0];
            return !column.IsStar &&
                column.TableStar == null &&
                IsCountStarExpr(column.Expression);
        }

        private static bool IsCountStarExpr(Expr? expr)
            => expr?.Kind == ExprKind.Function &&
               string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) &&
               expr.Over == null &&
               expr.Filter == null &&
               !expr.Distinct &&
               expr.Args is { Count: 1 } &&
               expr.Args[0].Kind == ExprKind.Star;

        public static IndexInfo? FindFirstFullIndex(DatabaseSchema schema, TableInfo table)
        {
            foreach (var index in schema.IndexesForTable(table.Name))
            {
                if (index.WhereExpr == null)
                    return index;
            }

            return null;
        }

        public static bool TryBuildTableAggSpec(
            Select select,
            TableInfo table,
            out TableAggSpec spec)
        {
            spec = null!;
            var funcs = new TableAggFuncSpec[select.Columns.Count];
            var columnSlots = new Dictionary<int, int>();
            var columnIndexes = new List<int>();
            var alias = select.From[0].Alias ?? select.From[0].TableName;

            for (int i = 0; i < select.Columns.Count; i++)
            {
                var expr = select.Columns[i].Expression;
                if (expr?.Kind != ExprKind.Function ||
                    expr.Over != null ||
                    expr.Filter != null ||
                    expr.Distinct)
                {
                    return false;
                }

                var kind = ToFastAggregateKind(expr.Name);
                if (kind == SatsaviAggFastKind.None)
                    return false;

                int argCount;
                int columnIndex;
                if (kind == SatsaviAggFastKind.Count &&
                    expr.Args is { Count: 1 } &&
                    expr.Args[0].Kind == ExprKind.Star)
                {
                    argCount = 0;
                    columnIndex = -1;
                }
                else
                {
                    if (expr.Args is not { Count: 1 } || expr.Args[0].Kind != ExprKind.Column)
                        return false;

                    var colExpr = expr.Args[0];
                    if (!string.IsNullOrEmpty(colExpr.TableName) &&
                        !string.Equals(colExpr.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    var column = table.FindColumn(colExpr.Name ?? "");
                    if (column == null)
                        return false;

                    columnIndex = column.Index;
                    argCount = 1;
                }

                int argSlot = -1;
                if (argCount > 0 && !columnSlots.TryGetValue(columnIndex, out argSlot))
                {
                    argSlot = columnIndexes.Count;
                    columnSlots[columnIndex] = argSlot;
                    columnIndexes.Add(columnIndex);
                }

                funcs[i] = new TableAggFuncSpec
                {
                    FastKind = kind,
                    ArgCount = argCount,
                    ColumnIndex = columnIndex,
                    ArgSlot = argSlot,
                    ResultColumnIndex = i
                };
            }

            spec = new TableAggSpec
            {
                Functions = funcs,
                ColumnIndexes = columnIndexes.ToArray()
            };
            return true;
        }

        private static SatsaviAggFastKind ToFastAggregateKind(string? name)
            => name?.ToLowerInvariant() switch
            {
                "count" => SatsaviAggFastKind.Count,
                "sum" => SatsaviAggFastKind.Sum,
                "total" => SatsaviAggFastKind.Total,
                "avg" => SatsaviAggFastKind.Avg,
                "min" => SatsaviAggFastKind.Min,
                "max" => SatsaviAggFastKind.Max,
                _ => SatsaviAggFastKind.None
            };
    }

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
            if (accessKind is not (AccessKind.IndexSeek or AccessKind.IndexRangeScan) ||
                accessNode.AccessPath is not { } accessPath ||
                accessPath.IndexName == null ||
                accessPath.RemainingTerms.Count != 0 ||
                _session.Schema.FindIndex(accessPath.IndexName) == null)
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
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, keyCols);
            }
            else if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
            {
                CompileIndexEqualityKey(accessPath, keyReg, ctx);
                Builder.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
            }
            else if (accessPath.LowerBound != null)
            {
                CompileIndexPrefix(accessPath, keyReg, ctx);
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
                var seekOp = accessPath.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                Builder.AddOp4Int(seekOp, indexCursor, exitLabel, keyReg, keyCols);
            }
            else if (prefixKeyCols > 0)
            {
                CompileIndexPrefix(accessPath, keyReg, ctx);
                Builder.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, prefixKeyCols);
            }
            else
            {
                Builder.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
            }

            var stopSpec = BuildIndexCountRangeStopSpec(accessPath, keyReg, keyCols, prefixKeyCols, ctx);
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

            int loopTop = EmitIndexRangePosition(accessPath, indexCursor, ctx, Builder, endLabel);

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
            TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index, table, indexCursor, b, skipRowLabel);
    }

}
