using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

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

        public void EmitGroupedAggregate(
            Select select,
            TableInfo table,
            GroupAggSpec spec,
            int[] orderByResultColumns)
        {
            var b = _session.Builder;
            EmitProgramHeader(b);

            const int tableCursor = 0;
            _session.OpenReadTable(table, tableCursor);

            var ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            b.AddOp4(Opcode.GroupAggOpen, spec.StateId, 0, 0,
                new P4Union { P = spec }, P4Type.GroupAggSpec);

            int groupKeyBase = ctx.AllocTemp(spec.KeyCount);
            int groupArgBase = spec.ArgSlotCount > 0 ? ctx.AllocTemp(spec.ArgSlotCount) : 0;

            int scanEndLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, tableCursor, scanEndLabel);
            int loopTop = b.Vdbe.NOp;
            int skipRowLabel = b.MakeLabel();

            if (select.Where != null)
            {
                if (!ExprCompiler.TryEmitJumpIfFalse(select.Where, skipRowLabel, ctx))
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(select.Where, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
                }
            }

            for (int i = 0; i < select.GroupBy!.Count; i++)
                ExprCompiler.Compile(select.GroupBy[i], groupKeyBase + i, ctx);

            var emittedArgSlots = spec.ArgSlotCount > 0 ? new bool[spec.ArgSlotCount] : [];
            foreach (var fn in spec.Functions)
            {
                if (fn.ArgCount <= 0)
                    continue;

                var args = select.Columns[fn.ResultColumnIndex].Expression!.Args!;
                for (int arg = 0; arg < fn.ArgCount; arg++)
                {
                    int slot = fn.ArgOffset + arg;
                    if (emittedArgSlots[slot])
                        continue;
                    emittedArgSlots[slot] = true;
                    ExprCompiler.Compile(args[arg], groupArgBase + slot, ctx);
                }
            }

            b.AddOp4(Opcode.GroupAggStep, spec.StateId, groupKeyBase, groupArgBase,
                new P4Union { P = spec }, P4Type.GroupAggSpec);

            b.ResolveLabel(skipRowLabel);
            b.AddOp2(Opcode.Next, tableCursor, loopTop);
            b.ResolveLabel(scanEndLabel);

            int resultBase = b.AllocReg(select.Columns.Count);
            SortState sort = orderByResultColumns.Length > 0
                ? EmitGroupedAggregateSortSetup(select, orderByResultColumns, ctx, b)
                : new SortState(-1, -1, 0);

            int groupEndLabel = b.MakeLabel();
            b.AddOp2(Opcode.GroupAggRewind, spec.StateId, groupEndLabel);
            int groupReadTop = b.Vdbe.NOp;
            for (int i = 0; i < select.Columns.Count; i++)
                b.AddOp2(Opcode.Null, 0, resultBase + i);
            b.AddOp4(Opcode.GroupAggLoad, spec.StateId, resultBase, 0,
                new P4Union { P = spec }, P4Type.GroupAggSpec);

            if (sort.HasSort)
            {
                for (int i = 0; i < orderByResultColumns.Length; i++)
                    b.AddOp2(Opcode.SCopy, resultBase + orderByResultColumns[i], sort.SortBase + i);
                for (int i = 0; i < select.Columns.Count; i++)
                    b.AddOp2(Opcode.SCopy, resultBase + i, sort.SortBase + sort.OrderByCount + i);
                b.AddOp3(Opcode.SorterInsert, sort.Cursor, sort.SortBase, sort.OrderByCount + select.Columns.Count);
            }
            else
            {
                b.AddOp2(Opcode.ResultRow, resultBase, select.Columns.Count);
            }

            b.AddOp2(Opcode.GroupAggNext, spec.StateId, groupReadTop);
            b.ResolveLabel(groupEndLabel);

            if (sort.HasSort)
                EmitSortDrain(sort, select.Columns.Count, new LimitState(-1, -1), b);

            b.AddOp0(Opcode.Halt);
            b.SetNumCols(select.Columns.Count);
            for (int i = 0; i < select.Columns.Count; i++)
                b.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
        }

        private static SortState EmitGroupedAggregateSortSetup(
            Select select,
            int[] orderByResultColumns,
            CompileContext ctx,
            VdbeBuilder b)
        {
            const int sorterCursor = 2;
            b.AllocCursor(sorterCursor + 1);

            var descFlags = new int[orderByResultColumns.Length];
            var collFlags = new string?[orderByResultColumns.Length];
            for (int i = 0; i < orderByResultColumns.Length; i++)
            {
                descFlags[i] = select.OrderBy![i].Desc ? 1 : 0;
                collFlags[i] = ExprCompiler.GetOrderByCollation(select.OrderBy[i].Expr, ctx);
            }

            b.AddOp4(Opcode.SorterOpen, sorterCursor, orderByResultColumns.Length, 0,
                new P4Union { Ai = descFlags, P = collFlags }, P4Type.IntArray);

            int sortBase = ctx.AllocTemp(orderByResultColumns.Length + select.Columns.Count);
            return new SortState(sorterCursor, sortBase, orderByResultColumns.Length);
        }
    }
}
