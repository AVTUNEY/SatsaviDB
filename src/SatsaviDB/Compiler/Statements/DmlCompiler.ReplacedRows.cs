using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private sealed class ReplacedRowEmitter
    {
        private readonly TableInfo _table;
        private readonly string _tableName;
        private readonly VdbeBuilder _b;
        private readonly CompileContext _ctx;
        private readonly DatabaseSchema _schema;
        private readonly int _tableCursor;
        private readonly Action<int, int> _deleteIndexEntries;
        private readonly ForeignKeyEmitter? _foreignKeys;
        private readonly bool _firesDeleteTriggers;
        private readonly List<ReplacedRow> _rows = new();

        internal ReplacedRowEmitter(TableInfo table, string tableName, VdbeBuilder b, CompileContext ctx,
            DatabaseSchema schema, int tableCursor, Action<int, int> deleteIndexEntries)
        {
            _table = table;
            _tableName = tableName;
            _b = b;
            _ctx = ctx;
            _schema = schema;
            _tableCursor = tableCursor;
            _deleteIndexEntries = deleteIndexEntries;
            _foreignKeys = schema.ForeignKeysEnabled && IsReferencedByForeignKey(table.Name, schema)
                ? new ForeignKeyEmitter(b, ctx, schema)
                : null;
            _firesDeleteTriggers = schema.RecursiveTriggers && schema.HasTriggerForTable(table, TriggerEvent.Delete);
        }

        internal bool RunsNestedStatements => _foreignKeys != null || _firesDeleteTriggers;

        internal ReplacedRow BeginSite()
        {
            var row = new ReplacedRow(_ctx.AllocTemp(), _ctx.AllocTemp(Math.Max(_table.Columns.Count, 1)), _ctx.AllocTemp());
            if (_foreignKeys != null)
            {
                _b.AddOp2(Opcode.Integer, 0, row.DeletedReg);
                _rows.Add(row);
            }

            return row;
        }

        internal void EmitDelete(ReplacedRow row, int rowidReg)
        {
            int columnCount = _table.Columns.Count;
            int done = _b.MakeLabel();
            _b.AddOp2(Opcode.SCopy, rowidReg, row.RowidReg);
            EmitStoredRowRead(_table, _tableName, _tableCursor, row.RowidReg, row.RowBase, _ctx);
            if (_firesDeleteTriggers)
            {
                TriggerCompiler.EmitTriggers(_table, TriggerEvent.Delete, TriggerTiming.Before, _schema, _b, done,
                    nCols: columnCount, oldRowBase: row.RowBase, conflict: ConflictClause.Replace,
                    oldRowidReg: row.RowidReg);
                _b.AddOp3(Opcode.NotExists, _tableCursor, done, row.RowidReg);
            }

            _foreignKeys?.EmitParentRestrictChecks(_table, row.RowBase, 0, restrictOnly: true, onDelete: true, null);
            _deleteIndexEntries(EmitCurrentRow(row), row.RowidReg);
            _b.AddOp2(Opcode.Delete, _tableCursor, 0);
            if (_foreignKeys != null)
            {
                _b.AddOp2(Opcode.Integer, 1, row.DeletedReg);
                _foreignKeys.EmitParentActions(_table, row.RowBase, 0, onDelete: true, null);
            }

            if (_firesDeleteTriggers)
            {
                TriggerCompiler.EmitTriggers(_table, TriggerEvent.Delete, TriggerTiming.After, _schema, _b, done,
                    nCols: columnCount, oldRowBase: row.RowBase, conflict: ConflictClause.Replace,
                    oldRowidReg: row.RowidReg);
            }

            _b.ResolveLabel(done);
        }

        internal void EmitNoActionChecks(int newRowBase)
        {
            foreach (var row in _rows)
            {
                int notDeleted = _b.MakeLabel();
                _b.AddOp2(Opcode.IfNot, row.DeletedReg, notDeleted);
                _foreignKeys!.EmitParentRestrictChecks(_table, row.RowBase, newRowBase, restrictOnly: false,
                    onDelete: true, null);
                _b.ResolveLabel(notDeleted);
            }

            _rows.Clear();
        }

        private int EmitCurrentRow(ReplacedRow row)
        {
            if (!_firesDeleteTriggers)
                return row.RowBase;
            int currentBase = _ctx.AllocTemp(Math.Max(_table.Columns.Count, 1));
            EmitStoredRowRead(_table, _tableName, _tableCursor, row.RowidReg, currentBase, _ctx);
            return currentBase;
        }
    }

    private static void EmitStoredRowRead(TableInfo table, string tableName, int cursor, int rowidReg, int rowBase, CompileContext ctx)
    {
        int rowidAlias = RowidAliasColumn(table);
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (i == rowidAlias)
                ctx.Builder.AddOp2(Opcode.SCopy, rowidReg, rowBase + i);
            else
                ExprCompiler.EmitTableColumnRead(ctx.Builder, cursor, i, table, rowBase + i);
        }

        EmitGeneratedColumns(table, rowBase, tableName, ctx, virtualOnly: true);
    }

    internal static void EmitConstraintCheckOfStoredRows(TableInfo stored, TableInfo rebuilt, DatabaseSchema schema, VdbeBuilder b)
    {
        const int cursor = 3;
        b.AllocCursor(cursor + 1);
        var ctx = new CompileContext { Builder = b, Schema = schema };
        ctx.Tables.Add((rebuilt.Name, rebuilt, cursor));
        int rowidReg = ctx.AllocTemp();
        int rowBase = ctx.AllocTemp(rebuilt.Columns.Count);
        int end = b.MakeLabel();
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, cursor, stored.RootPage > 0 ? stored.RootPage : 1, stored);
        b.AddOp2(Opcode.Rewind, cursor, end);
        int next = b.Vdbe.NOp;
        b.AddOp2(Opcode.Rowid, cursor, rowidReg);
        EmitStoredRowRead(rebuilt, rebuilt.Name, cursor, rowidReg, rowBase, ctx);
        EmitAddedColumnCheck(rebuilt, rowBase, ctx);
        b.AddOp2(Opcode.Next, cursor, next);
        b.ResolveLabel(end);
        b.AddOp1(Opcode.Close, cursor);
    }

    private static void EmitAddedColumnCheck(TableInfo table, int rowBase, CompileContext ctx)
    {
        VdbeBuilder b = ctx.Builder;
        int failed = b.MakeLabel();
        int valid = b.MakeLabel();
        int addedIndex = table.Columns.Count - 1;
        if (table.Columns[addedIndex].NotNull)
        {
            int present = b.MakeLabel();
            b.AddOp2(Opcode.NotNull, rowBase + addedIndex, present);
            b.AddOp4Str(Opcode.Halt, (int)ResultCode.Error, 0, 0, "NOT NULL constraint failed");
            b.ResolveLabel(present);
        }

        CompileContext rowContext = CreateRowContext(ctx, rowBase, table, table.Name);
        foreach (Expr check in table.CheckExprs)
        {
            int condition = ctx.AllocTemp();
            int holds = b.MakeLabel();
            ExprCompiler.Compile(check, condition, rowContext);
            b.AddOp2(Opcode.IsNull, condition, holds);
            b.AddOp2(Opcode.IfNot, condition, failed);
            b.ResolveLabel(holds);
        }

        b.AddOp2(Opcode.Goto, 0, valid);
        b.ResolveLabel(failed);
        b.AddOp4Str(Opcode.Halt, (int)ResultCode.Error, 0, 0, "CHECK constraint failed");
        b.ResolveLabel(valid);
    }

    private readonly record struct ReplacedRow(int RowidReg, int RowBase, int DeletedReg);
}
