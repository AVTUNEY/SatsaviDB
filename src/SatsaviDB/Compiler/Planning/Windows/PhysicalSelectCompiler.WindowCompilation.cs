using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Functions;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompilePhysicalWindowSelect(
        Select sel,
        PhysicalResultShape resultShape,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (!resultShape.HasWindowFunctions || resultShape.IsAggregate)
            return false;

        new WindowSelectEmitter(sel, resultShape.ResultExprs, ctx, b).Emit(ref cursorCount, cursorMap);
        return true;
    }

    private sealed class WindowSelectEmitter
    {
        private readonly Select _select;
        private readonly List<ResultColumn> _results;
        private readonly CompileContext _ctx;
        private readonly VdbeBuilder _b;
        private readonly List<Expr> _functions = new();
        private readonly List<Expr> _stored = new();
        private readonly Dictionary<Expr, int> _storedColumns = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<Expr, int> _constantRegisters = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, int> _frames = new(StringComparer.Ordinal);
        private readonly List<(Expr? Offset, bool IsEnd, bool IsRange, int Register)> _frameOffsets = new();
        private readonly List<(int FrameBase, WindowFrameSpec Spec)> _frameSpecs = new();
        private readonly Dictionary<Expr, int> _functionRegisters = new(ReferenceEqualityComparer.Instance);
        private readonly WindowSpec _spec;
        private readonly int _partitionKeyCount;
        private readonly int _keyCount;
        private int _sorterCursor;
        private int _rowBase;

        public WindowSelectEmitter(Select select, List<ResultColumn> results, CompileContext ctx, VdbeBuilder b)
        {
            _select = select;
            _results = results;
            _ctx = ctx;
            _b = b;
            foreach (ResultColumn result in results)
                CollectWindowFuncExprs(result.Expression, _functions);
            if (select.OrderBy != null)
            {
                foreach (OrderByItem item in select.OrderBy)
                    CollectWindowFuncExprs(item.Expr, _functions);
            }

            EnsureSingleWindowOrdering();
            _spec = _functions[0].Over!;
            _partitionKeyCount = _spec.PartitionBy?.Count ?? 0;
            _keyCount = _partitionKeyCount;
            foreach (OrderByItem item in _spec.OrderBy ?? [])
                _keyCount += item.ReversesNulls ? 2 : 1;
        }

        private int SorterKeySlots => Math.Max(_keyCount, 1);

        private bool HasOuterOrderBy => _select.OrderBy is { Count: > 0 };

        private void EnsureSingleWindowOrdering()
        {
            string ordering = WindowPartitionAndOrderKey(_functions[0].Over!);
            foreach (Expr function in _functions)
            {
                if (WindowPartitionAndOrderKey(function.Over!) != ordering)
                    throw new SatsaviException(
                        "window functions with different PARTITION BY or ORDER BY in one SELECT are not supported");
            }
        }

        public void Emit(ref int cursorCount, List<(int cursor, int endLabel)> cursorMap)
        {
            PlanStoredColumns();
            _sorterCursor = cursorCount++;
            _b.AllocCursor(_sorterCursor + 1);
            EmitWindowSorterOpen();
            EmitSourceScan(cursorMap);
            _b.AddOp1(Opcode.SorterSort, _sorterCursor);

            int outerSorter = -1;
            if (HasOuterOrderBy)
            {
                outerSorter = cursorCount++;
                _b.AllocCursor(outerSorter + 1);
                EmitOuterSorterOpen(outerSorter);
            }

            int halt = _b.MakeLabel();
            (int limitReg, int offsetReg) = EmitLimits(halt);
            EmitWindowPass(outerSorter, limitReg, offsetReg, halt);
            if (HasOuterOrderBy)
                EmitOuterDrain(outerSorter, limitReg, offsetReg, halt);
            _b.ResolveLabel(halt);
            _b.AddOp0(Opcode.Halt);

            _b.SetNumCols(_results.Count);
            for (int i = 0; i < _results.Count; i++)
                _b.SetColName(i, 0, _results[i].Alias ?? ExprToName(_results[i].Expression) ?? $"col{i}");
        }

        private void PlanStoredColumns()
        {
            foreach (ResultColumn result in _results)
                StoreRowExpressions(result.Expression!);
            if (_select.OrderBy != null)
            {
                foreach (OrderByItem item in _select.OrderBy)
                    StoreRowExpressions(item.Expr);
            }

            foreach (Expr function in _functions)
            {
                if (function.Filter != null)
                    StoreColumn(function.Filter);
                foreach (Expr argument in WindowArguments(function))
                    PlanArgument(argument);
            }
        }

        private void StoreRowExpressions(Expr expr)
        {
            if (expr.Over != null || IsCompileTimeConstant(expr))
                return;
            if (!HasWindowFunc(expr))
            {
                StoreColumn(expr);
                return;
            }

            if (expr.LeftExpr != null)
                StoreRowExpressions(expr.LeftExpr);
            expr.Args?.ForEach(StoreRowExpressions);
        }

        private void StoreColumn(Expr expr)
        {
            if (_storedColumns.TryAdd(expr, _stored.Count))
                _stored.Add(expr);
        }

        private void PlanArgument(Expr argument)
        {
            if (!IsCompileTimeConstant(argument))
                StoreColumn(argument);
            else if (!_constantRegisters.ContainsKey(argument))
                _constantRegisters.Add(argument, _ctx.AllocTemp());
        }

        private static List<Expr> WindowArguments(Expr function)
            => function.Args is null or [{ Kind: ExprKind.Star }] ? [] : function.Args;

        private static bool IsCompileTimeConstant(Expr expr)
            => expr.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Blob or ExprKind.Lit_Null;

        private void EmitWindowSorterOpen()
        {
            var descending = new int[SorterKeySlots];
            var collations = new string?[SorterKeySlots];
            int key = 0;
            foreach (Expr partition in _spec.PartitionBy ?? [])
                collations[key++] = ExprCompiler.GetOrderByCollation(partition, _ctx);
            foreach (OrderByItem item in _spec.OrderBy ?? [])
            {
                if (item.ReversesNulls)
                    descending[key++] = item.Desc ? 1 : 0;
                descending[key] = item.Desc ? 1 : 0;
                collations[key++] = ExprCompiler.GetOrderByCollation(item.Expr, _ctx);
            }

            bool isCollated = Array.Exists(collations, static collation => collation != null);
            _b.AddOp4(Opcode.SorterOpen, _sorterCursor, SorterKeySlots, 0,
                new P4Union { Ai = descending, P = isCollated ? collations : null }, P4Type.IntArray);
        }

        private void EmitSourceScan(List<(int cursor, int endLabel)> cursorMap)
        {
            int rowBase = _ctx.AllocTemp(SorterKeySlots + Math.Max(_stored.Count, 1));
            var loopTops = new List<int>(cursorMap.Count);
            foreach ((int cursor, int endLabel) in cursorMap)
            {
                _b.AddOp2(Opcode.Rewind, cursor, endLabel);
                loopTops.Add(_b.Vdbe.NOp);
            }

            int skipRow = _b.MakeLabel();
            for (int i = 1; i < cursorMap.Count && i < _select.From.Count; i++)
                EmitSkipUnlessTrue(BuildJoinCondExpr(_select.From[i]), skipRow);
            EmitSkipUnlessTrue(_select.Where, skipRow);

            EmitSortKeys(rowBase);
            for (int i = 0; i < _stored.Count; i++)
                ExprCompiler.Compile(_stored[i], rowBase + SorterKeySlots + i, _ctx);
            _b.AddOp3(Opcode.SorterInsert, _sorterCursor, rowBase, SorterKeySlots + _stored.Count);

            _b.ResolveLabel(skipRow);
            for (int i = cursorMap.Count - 1; i >= 0; i--)
            {
                _b.AddOp2(Opcode.Next, cursorMap[i].cursor, loopTops[i]);
                _b.ResolveLabel(cursorMap[i].endLabel);
            }
        }

        private void EmitSkipUnlessTrue(Expr? condition, int skipRow)
        {
            if (condition == null)
                return;
            int conditionReg = _ctx.AllocTemp();
            ExprCompiler.Compile(condition, conditionReg, _ctx);
            _b.AddOp2(Opcode.IfNot, conditionReg, skipRow);
        }

        private void EmitSortKeys(int keyBase)
        {
            if (_keyCount == 0)
                _b.AddOp2(Opcode.Null, 0, keyBase);
            int key = keyBase;
            foreach (Expr partition in _spec.PartitionBy ?? [])
                ExprCompiler.Compile(partition, key++, _ctx);
            foreach (OrderByItem item in _spec.OrderBy ?? [])
            {
                if (item.ReversesNulls)
                {
                    ExprCompiler.Compile(item.Expr, key + 1, _ctx);
                    EmitIsNull(key + 1, key);
                    key += 2;
                    continue;
                }

                ExprCompiler.Compile(item.Expr, key++, _ctx);
            }
        }

        private void EmitIsNull(int valueReg, int targetReg)
        {
            int done = _b.MakeLabel();
            _b.AddOp2(Opcode.Integer, 1, targetReg);
            _b.AddOp2(Opcode.IsNull, valueReg, done);
            _b.AddOp2(Opcode.Integer, 0, targetReg);
            _b.ResolveLabel(done);
        }

        private void EmitOuterSorterOpen(int outerSorter)
        {
            int count = _select.OrderBy!.Count;
            var descending = new int[count];
            var collations = new string?[count];
            for (int i = 0; i < count; i++)
            {
                descending[i] = _select.OrderBy[i].Desc ? 1 : 0;
                collations[i] = OrderByTermCollation(_select, _select.OrderBy[i].Expr, _ctx);
            }

            _b.AddOp4(Opcode.SorterOpen, outerSorter, count, 0,
                new P4Union { Ai = descending, P = collations }, P4Type.IntArray);
        }

        private (int LimitReg, int OffsetReg) EmitLimits(int halt)
        {
            int limitReg = -1;
            int offsetReg = -1;
            if (_select.Limit != null)
            {
                limitReg = _ctx.AllocTemp();
                ExprCompiler.CompileRowCount(_select.Limit, limitReg, _ctx);
                _b.AddOp2(Opcode.IfNot, limitReg, halt);
            }

            if (_select.Offset != null)
            {
                offsetReg = _ctx.AllocTemp();
                ExprCompiler.CompileRowCount(_select.Offset, offsetReg, _ctx);
            }

            return (limitReg, offsetReg);
        }

        private void EmitWindowPass(int outerSorter, int limitReg, int offsetReg, int halt)
        {
            int passEnd = _b.MakeLabel();
            _rowBase = _ctx.AllocTemp(WindowRowRegisters.Count);
            List<Action> functionSteps = PlanFunctions();
            foreach ((int frameBase, _) in _frameSpecs)
                _b.AddOp2(Opcode.Integer, -1, frameBase + WindowFrameRegisters.TrackedPartition);
            foreach ((Expr constant, int register) in _constantRegisters)
                ExprCompiler.Compile(constant, register, _ctx);

            _b.AddOp2(Opcode.Rewind, _sorterCursor, passEnd);
            foreach ((Expr? offset, bool isEnd, bool isRange, int register) in _frameOffsets)
            {
                ExprCompiler.Compile(offset!, register, _ctx);
                _b.AddOp3(Opcode.WindowFrameOffset, register, isEnd ? 1 : 0, isRange ? 1 : 0);
            }

            int loopTop = _b.Vdbe.NOp;
            EmitWindowOperator(Opcode.WindowRow, 0, _rowBase,
                new WindowRowSpec
                {
                    PartitionKeyCount = _partitionKeyCount,
                    KeyCount = _keyCount,
                    TracksPeers = _functions.Exists(ReadsPeers),
                });
            foreach ((int frameBase, WindowFrameSpec spec) in _frameSpecs)
                EmitWindowOperator(Opcode.WindowFrame, 0, frameBase, spec);
            foreach (Action step in functionSteps)
                step();

            int resultBase = EmitResultColumns(out int storedBase);
            int nextRow = _b.MakeLabel();
            if (outerSorter >= 0)
                EmitOuterInsert(outerSorter, resultBase, storedBase);
            else
                EmitResultRow(resultBase, limitReg, offsetReg, nextRow, halt);
            _b.ResolveLabel(nextRow);
            _b.AddOp2(Opcode.SorterNext, _sorterCursor, loopTop);
            _b.ResolveLabel(passEnd);
        }

        private static bool ReadsPeers(Expr function)
        {
            if (TryGetValueKind(function.Name, out WindowValueKind kind) && kind < WindowValueKind.FirstValue)
                return kind is WindowValueKind.Rank or WindowValueKind.DenseRank or WindowValueKind.PercentRank or
                    WindowValueKind.CumeDist;
            WindowSpec window = function.Over!;
            return window.FrameType != WindowFrameType.Rows ||
                   window.Exclusion is WindowFrameExclusion.Group or WindowFrameExclusion.Ties;
        }

        private List<Action> PlanFunctions()
        {
            var steps = new List<Action>(_functions.Count);
            foreach (Expr function in _functions)
            {
                int resultReg = _ctx.AllocTemp();
                _functionRegisters[function] = resultReg;
                steps.Add(TryGetValueKind(function.Name, out WindowValueKind kind)
                    ? PlanValueFunction(function, kind, resultReg)
                    : PlanAggregateFunction(function, resultReg));
            }

            return steps;
        }

        private Action PlanValueFunction(Expr function, WindowValueKind kind, int resultReg)
        {
            bool readsFrame = kind is WindowValueKind.FirstValue or WindowValueKind.LastValue or WindowValueKind.NthValue;
            var spec = new WindowValueSpec
            {
                Kind = kind,
                Arguments = ArgumentSlots(function),
                RowBase = _rowBase,
                FrameBase = readsFrame ? PlanFrame(function.Over!) : 0,
            };
            return () => EmitWindowOperator(Opcode.WindowValue, resultReg, 0, spec);
        }

        private Action PlanAggregateFunction(Expr function, int resultReg)
        {
            string name = (function.Name ?? "").ToLowerInvariant() + AggregateCollationSuffix(function, _ctx);
            WindowSpec window = function.Over!;
            int accumulator = _ctx.AllocTemp();
            int state = _ctx.AllocTemp(WindowAggregateRegisters.Count);
            _b.AddOp2(Opcode.Integer, -1, state + WindowAggregateRegisters.TrackedPartition);
            var spec = new WindowAggregateSpec
            {
                Function = FunctionRegistry.LookupAggregate(name) ??
                    throw new SatsaviException($"{name}() may not be used as a window function"),
                Arguments = ArgumentSlots(function),
                FilterColumn = function.Filter == null ? -1 : _storedColumns[function.Filter],
                RowBase = _rowBase,
                FrameBase = PlanFrame(window),
                StateBase = state,
                StartsAfterCurrentRow = window.FrameStart == WindowFrameBound.Following,
                StartsAtPartition = window.FrameStart == WindowFrameBound.UnboundedPreceding,
                HasExclusion = window.Exclusion != WindowFrameExclusion.None,
                PrefersLastOfEqualValues = window.FrameStart != WindowFrameBound.UnboundedPreceding &&
                    window.Exclusion == WindowFrameExclusion.None &&
                    function.Name?.ToUpperInvariant() is "MIN" or "MAX",
            };
            return () => EmitWindowOperator(Opcode.WindowAggregate, resultReg, accumulator, spec);
        }

        private int[] ArgumentSlots(Expr function)
            => WindowArguments(function).ConvertAll(argument =>
                _storedColumns.TryGetValue(argument, out int column) ? column : ~_constantRegisters[argument]).ToArray();

        private int PlanFrame(WindowSpec window)
        {
            string key = FrameKey(window);
            if (_frames.TryGetValue(key, out int existing))
                return existing;

            int frameBase = _ctx.AllocTemp(WindowFrameRegisters.Count);
            OrderByItem? rangeItem = window.OrderBy is [var single] ? single : null;
            bool isRange = window.FrameType == WindowFrameType.Range;
            _frameSpecs.Add((frameBase, new WindowFrameSpec
            {
                Type = window.FrameType,
                Start = window.FrameStart,
                End = window.FrameEnd,
                StartOffsetReg = PlanFrameOffset(window.FrameStartOffset, isEnd: false, isRange),
                EndOffsetReg = PlanFrameOffset(window.FrameEndOffset, isEnd: true, isRange),
                Exclusion = window.Exclusion,
                RowBase = _rowBase,
                PartitionKeyCount = _partitionKeyCount,
                KeyCount = _keyCount,
                RangeDescending = rangeItem?.Desc == true,
                RangeNullsFirst = rangeItem != null && rangeItem.Desc == rangeItem.ReversesNulls,
            }));
            _frames.Add(key, frameBase);
            return frameBase;
        }

        private int PlanFrameOffset(Expr? offset, bool isEnd, bool isRange)
        {
            if (offset == null)
                return 0;
            int register = _ctx.AllocTemp();
            _frameOffsets.Add((offset, isEnd, isRange, register));
            return register;
        }

        private static string FrameKey(WindowSpec window)
            => $"{window.FrameType}|{window.FrameStart}|{StatementSerializer.ExprToSql(window.FrameStartOffset)}|" +
               $"{window.FrameEnd}|{StatementSerializer.ExprToSql(window.FrameEndOffset)}|{window.Exclusion}";

        private void EmitWindowOperator(Opcode opcode, int p2, int p3, object spec)
            => _b.AddOp4(opcode, _sorterCursor, p2, p3, new P4Union { P = spec }, P4Type.WindowOperatorSpec);

        private int EmitResultColumns(out int storedBase)
        {
            storedBase = _ctx.AllocTemp(Math.Max(_stored.Count, 1));
            if (_stored.Count > 0)
                _b.AddOp3(Opcode.SorterData, _sorterCursor, storedBase, _stored.Count);

            var computed = new Dictionary<Expr, int>(_functionRegisters, ReferenceEqualityComparer.Instance);
            foreach ((Expr expr, int column) in _storedColumns)
                computed[expr] = storedBase + column;
            _ctx.HavingResultExprMap = computed;

            int resultBase = _ctx.AllocTemp(_results.Count);
            for (int i = 0; i < _results.Count; i++)
                ExprCompiler.Compile(_results[i].Expression!, resultBase + i, _ctx);
            return resultBase;
        }

        private void EmitOuterInsert(int outerSorter, int resultBase, int storedBase)
        {
            List<OrderByItem> orderBy = _select.OrderBy!;
            int rowBase = _ctx.AllocTemp(orderBy.Count + _results.Count);
            for (int i = 0; i < orderBy.Count; i++)
                ExprCompiler.Compile(orderBy[i].Expr, rowBase + i, _ctx);
            for (int i = 0; i < _results.Count; i++)
                _b.AddOp2(Opcode.SCopy, resultBase + i, rowBase + orderBy.Count + i);
            _b.AddOp3(Opcode.SorterInsert, outerSorter, rowBase, orderBy.Count + _results.Count);
        }

        private void EmitOuterDrain(int outerSorter, int limitReg, int offsetReg, int halt)
        {
            _ctx.HavingResultExprMap = null;
            int resultBase = _ctx.AllocTemp(_results.Count);
            _b.AddOp1(Opcode.SorterSort, outerSorter);
            _b.AddOp2(Opcode.Rewind, outerSorter, halt);
            int loopTop = _b.Vdbe.NOp;
            int nextRow = _b.MakeLabel();
            _b.AddOp3(Opcode.SorterData, outerSorter, resultBase, _results.Count);
            EmitResultRow(resultBase, limitReg, offsetReg, nextRow, halt);
            _b.ResolveLabel(nextRow);
            _b.AddOp2(Opcode.SorterNext, outerSorter, loopTop);
        }

        private void EmitResultRow(int resultBase, int limitReg, int offsetReg, int nextRow, int halt)
        {
            _ctx.HavingResultExprMap = null;
            if (offsetReg >= 0)
            {
                int emit = _b.MakeLabel();
                _b.AddOp2(Opcode.IfNot, offsetReg, emit);
                _b.AddOp2(Opcode.AddImm, offsetReg, -1);
                _b.AddOp2(Opcode.Goto, 0, nextRow);
                _b.ResolveLabel(emit);
            }

            _b.AddOp2(Opcode.ResultRow, resultBase, _results.Count);
            if (limitReg >= 0)
                _b.AddOp2(Opcode.DecrJumpZero, limitReg, halt);
        }
    }

    private static bool TryGetValueKind(string? functionName, out WindowValueKind kind)
    {
        WindowValueKind? found = functionName?.ToUpperInvariant() switch
        {
            "ROW_NUMBER" => WindowValueKind.RowNumber,
            "RANK" => WindowValueKind.Rank,
            "DENSE_RANK" => WindowValueKind.DenseRank,
            "PERCENT_RANK" => WindowValueKind.PercentRank,
            "CUME_DIST" => WindowValueKind.CumeDist,
            "NTILE" => WindowValueKind.Ntile,
            "LAG" => WindowValueKind.Lag,
            "LEAD" => WindowValueKind.Lead,
            "FIRST_VALUE" => WindowValueKind.FirstValue,
            "LAST_VALUE" => WindowValueKind.LastValue,
            "NTH_VALUE" => WindowValueKind.NthValue,
            _ => null,
        };
        kind = found.GetValueOrDefault();
        return found != null;
    }
}
