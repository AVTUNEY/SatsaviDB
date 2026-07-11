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
}
