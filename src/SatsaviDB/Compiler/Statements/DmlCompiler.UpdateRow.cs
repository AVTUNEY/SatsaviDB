using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private const int UpdateTableCursor = 0;
    private const int UpdateIndexCursorBase = 100;
    private const int RowidSetTarget = -2;

    private sealed class UpdateRowCompilation
    {
        private readonly UpdateStmt _upd;
        private readonly TableInfo _table;
        private readonly VdbeBuilder _b;
        private readonly CompileContext _ctx;
        private readonly DatabaseSchema _schema;
        private readonly ForeignKeyEmitter? _foreignKeys;
        private readonly string[] _updatedColumns;
        private readonly string[] _foreignKeyColumns;
        private readonly int[] _setColumns;
        private readonly int _rowidSet;
        private readonly int _rowidAlias;
        private readonly int _columnCount;
        private readonly List<IndexInfo> _openIndexes = new();
        private readonly List<bool> _maintained = new();
        private readonly bool _hasBeforeTriggers;
        private int _oldBase;
        private int _newBase;
        private int _valueBase;
        private int _oldRowid;
        private int _newRowid;
        private int _record;

        internal UpdateRowCompilation(UpdateStmt upd, TableInfo table, VdbeBuilder b, CompileContext ctx,
            DatabaseSchema schema, string[] updatedColumns)
        {
            _upd = upd;
            _table = table;
            _b = b;
            _ctx = ctx;
            _schema = schema;
            _updatedColumns = updatedColumns;
            _columnCount = table.Columns.Count;
            _rowidAlias = RowidAliasColumn(table);
            _setColumns = new int[upd.Sets.Count];
            _rowidSet = -1;
            for (int i = 0; i < upd.Sets.Count; i++)
            {
                _setColumns[i] = ResolveSetColumn(upd.Sets[i].Col);
                if (_setColumns[i] == RowidSetTarget || (_rowidAlias >= 0 && _setColumns[i] == _rowidAlias))
                    _rowidSet = i;
            }

            _foreignKeyColumns = MovesRows && _rowidAlias >= 0
                ? [.. updatedColumns, table.Columns[_rowidAlias].Name]
                : updatedColumns;
            _foreignKeys = ForeignKeysApply(table, schema) ? new ForeignKeyEmitter(b, ctx, schema) : null;
            _hasBeforeTriggers = schema.TriggersForTable(table, TriggerEvent.Update, TriggerTiming.Before,
                updatedColumns).Any();
            SelectIndexes();
        }

        internal bool MovesRows => _rowidSet >= 0;

        internal bool NeedsTwoPass => MovesRows || DeletesConflictingRows;

        internal int OpenIndexCount => _openIndexes.Count;

        internal List<IndexInfo> MaintainedIndexes
        {
            get
            {
                var maintained = new List<IndexInfo>();
                for (int i = 0; i < _openIndexes.Count; i++)
                {
                    if (_maintained[i])
                        maintained.Add(_openIndexes[i]);
                }

                return maintained;
            }
        }

        private ConflictClause Mode => _upd.OnConflict;

        private bool ProbesUniqueIndexes => Mode is ConflictClause.Ignore or ConflictClause.Replace
            or ConflictClause.Fail or ConflictClause.Rollback;

        private bool DeletesConflictingRows
        {
            get
            {
                if (Mode != ConflictClause.Replace)
                    return false;
                if (MovesRows)
                    return true;
                for (int i = 0; i < _openIndexes.Count; i++)
                {
                    if (_maintained[i] && _openIndexes[i].Unique)
                        return true;
                }

                return false;
            }
        }

        private int ResolveSetColumn(string name)
        {
            int column = _table.ColumnIndex(name);
            if (column >= 0)
                return column;
            if (!_table.WithoutRowid && IsRowidName(name))
                return RowidSetTarget;
            throw new SatsaviException($"no such column: {name}");
        }

        private void SelectIndexes()
        {
            var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _upd.Sets.Count; i++)
            {
                if (!IsIdentityColumnAssignment(_upd, _upd.Sets[i].Col, _upd.Sets[i].Val))
                    changed.Add(_upd.Sets[i].Col);
            }

            bool openAll = MovesRows || Mode == ConflictClause.Replace;
            foreach (var index in _schema.IndexesForTable(_table))
            {
                bool maintained = MovesRows || IndexDependsOnAnyColumn(index, changed);
                if (!maintained && !openAll)
                    continue;
                _openIndexes.Add(index);
                _maintained.Add(maintained);
            }

            if (Mode == ConflictClause.Replace && !DeletesConflictingRows)
            {
                for (int i = _openIndexes.Count - 1; i >= 0; i--)
                {
                    if (_maintained[i])
                        continue;
                    _openIndexes.RemoveAt(i);
                    _maintained.RemoveAt(i);
                }
            }
        }

        internal bool Maintains(string indexName)
        {
            for (int i = 0; i < _openIndexes.Count; i++)
            {
                if (_maintained[i] && string.Equals(_openIndexes[i].Name, indexName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        internal void OpenIndexes()
        {
            for (int i = 0; i < _openIndexes.Count; i++)
                _b.AddOp4Str(Opcode.OpenIndex, UpdateIndexCursorBase + i, 0, 0, _openIndexes[i].Name);
        }

        internal void AllocateRegisters()
        {
            int columns = Math.Max(_columnCount, 1);
            _oldBase = _ctx.AllocTemp(columns);
            _newBase = _ctx.AllocTemp(columns);
            _valueBase = _ctx.AllocTemp(Math.Max(_upd.Sets.Count, 1));
            _oldRowid = _ctx.AllocTemp();
            _newRowid = _ctx.AllocTemp();
            _record = _ctx.AllocTemp();
        }

        internal int SetValueCount => _upd.Sets.Count;

        internal void EmitSetValues(int targetBase)
        {
            for (int i = 0; i < _upd.Sets.Count; i++)
                ExprCompiler.Compile(_upd.Sets[i].Val, targetBase + i, _ctx);
        }

        internal void EmitRow(int skipLabel, int presetValues = 0)
        {
            _b.AddOp2(Opcode.Rowid, UpdateTableCursor, _oldRowid);
            for (int ci = 0; ci < _columnCount; ci++)
            {
                if (ci == _rowidAlias)
                    _b.AddOp2(Opcode.SCopy, _oldRowid, _oldBase + ci);
                else
                    ExprCompiler.EmitTableColumnRead(_b, UpdateTableCursor, ci, _table, _oldBase + ci);
            }

            if (presetValues > 0)
            {
                for (int i = 0; i < _upd.Sets.Count; i++)
                    _b.AddOp2(Opcode.SCopy, presetValues + i, _valueBase + i);
            }
            else
            {
                EmitSetValues(_valueBase);
            }

            for (int ci = 0; ci < _columnCount; ci++)
                _b.AddOp2(Opcode.SCopy, _oldBase + ci, _newBase + ci);
            for (int i = 0; i < _upd.Sets.Count; i++)
            {
                if (_setColumns[i] >= 0)
                    _b.AddOp2(Opcode.SCopy, _valueBase + i, _newBase + _setColumns[i]);
            }

            EmitNewRowid();
            EmitStoredGeneratedColumns();
            ExprCompiler.EmitStorageAffinity(_b, _table, _newBase, _columnCount);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Update, TriggerTiming.Before, _schema, _b,
                newRowBase: _newBase, nCols: _columnCount, oldRowBase: _oldBase, updatedCols: _updatedColumns);
            if (_hasBeforeTriggers)
                _b.AddOp3(Opcode.NotExists, UpdateTableCursor, skipLabel, _oldRowid);
            EmitNotNullAndCheckConstraints(skipLabel);
            if (_table.IsStrict)
                EmitStrictTypeChecks(_table, _newBase, _b);
            EmitRowidConflict(skipLabel);
            EmitUniqueConflicts(skipLabel);
            _foreignKeys?.EmitParentRestrictChecks(_table, _oldBase, _newBase, restrictOnly: true, onDelete: false,
                _foreignKeyColumns);
            if (MovesRows || DeletesConflictingRows)
                _b.AddOp3(Opcode.NotExists, UpdateTableCursor, skipLabel, _oldRowid);

            EmitIndexWrites(Opcode.IdxDelete, _oldBase, _oldRowid, maintainedOnly: true);
            _b.AddOp3(Opcode.MakeRecord, _newBase, _columnCount, _record);
            EmitTableWrite();
            EmitIndexWrites(Opcode.IdxInsert, _newBase, _newRowid, maintainedOnly: true);

            if (_foreignKeys != null)
            {
                _foreignKeys.EmitChildChecks(_table, _newBase, _updatedColumns);
                _foreignKeys.EmitParentActions(_table, _oldBase, _newBase, onDelete: false, _foreignKeyColumns);
                _foreignKeys.EmitParentRestrictChecks(_table, _oldBase, _newBase, restrictOnly: false, onDelete: false,
                    _foreignKeyColumns);
            }

            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Update, TriggerTiming.After, _schema, _b,
                newRowBase: _newBase, nCols: _columnCount, oldRowBase: _oldBase, updatedCols: _updatedColumns);
            if (_upd.Returning is { Count: > 0 })
                EmitReturningFromRegs(_upd.Returning, _newBase, _columnCount, _newRowid, _table, _ctx, _b);
        }

        private void EmitNewRowid()
        {
            if (!MovesRows)
            {
                _b.AddOp2(Opcode.SCopy, _oldRowid, _newRowid);
                return;
            }

            int isInteger = _b.MakeLabel();
            _b.AddOp2(Opcode.SCopy, _valueBase + _rowidSet, _newRowid);
            int check = _b.AddOp2(Opcode.MustBeInt, _newRowid, 0);
            _b.AddOp2(Opcode.Goto, 0, isInteger);
            _b.JumpHere(check);
            _b.AddOp4Str(Opcode.Halt, (int)ResultCode.Mismatch, 0, 0, "datatype mismatch");
            _b.ResolveLabel(isInteger);
            if (_rowidAlias >= 0)
                _b.AddOp2(Opcode.SCopy, _newRowid, _newBase + _rowidAlias);
        }

        private void EmitStoredGeneratedColumns()
        {
            CompileContext? rowContext = null;
            for (int i = 0; i < _columnCount; i++)
            {
                var column = _table.Columns[i];
                if (!column.IsGenerated || !column.IsStored || column.GeneratedExpr == null)
                    continue;
                rowContext ??= CreateRowContext(_ctx, _newBase, _table, _upd.Table);
                ExprCompiler.Compile(column.GeneratedExpr, _newBase + i, rowContext);
            }
        }

        private void EmitNotNullAndCheckConstraints(int skipLabel)
        {
            if (Mode == ConflictClause.Ignore)
            {
                EmitCheckConstraints(_table, _newBase, _upd.Table, _ctx, _b, _schema, ConstraintAction.Abort, skipLabel);
                return;
            }

            if (Mode == ConflictClause.Replace)
                EmitNotNullDefaults();
            EmitCheckConstraints(_table, _newBase, _upd.Table, _ctx, _b, _schema, HaltAction());
        }

        private void EmitNotNullDefaults()
        {
            var rowContext = CreateRowContext(_ctx, _newBase, _table, _upd.Table);
            for (int i = 0; i < _columnCount; i++)
            {
                var column = _table.Columns[i];
                if (!column.NotNull || column.IsGenerated || column.DefaultExpr == null)
                    continue;
                int present = _b.MakeLabel();
                _b.AddOp2(Opcode.NotNull, _newBase + i, present);
                ExprCompiler.Compile(column.DefaultExpr, _newBase + i, rowContext);
                _b.ResolveLabel(present);
            }
        }

        private int HaltAction() => Mode switch
        {
            ConflictClause.Fail => ConstraintAction.Fail,
            ConflictClause.Rollback => ConstraintAction.Rollback,
            _ => ConstraintAction.Abort,
        };

        private void EmitRowidConflict(int skipLabel)
        {
            if (!MovesRows)
                return;

            int noConflict = _b.MakeLabel();
            _b.AddOp3(Opcode.Eq, _newRowid, noConflict, _oldRowid);
            _b.AddOp3(Opcode.NotExists, UpdateTableCursor, noConflict, _newRowid);
            if (Mode == ConflictClause.Ignore)
            {
                _b.AddOp2(Opcode.Goto, 0, skipLabel);
            }
            else if (Mode == ConflictClause.Replace)
            {
                EmitDeleteCurrentRow(_newRowid);
            }
            else
            {
                string keyName = _rowidAlias >= 0 ? _table.Columns[_rowidAlias].Name : "rowid";
                int code = _rowidAlias >= 0 ? ExtendedResultCode.ConstraintPrimaryKey : ExtendedResultCode.ConstraintRowId;
                _b.AddOp4Str(Opcode.Halt, code, HaltAction(), 0, $"UNIQUE constraint failed: {_upd.Table}.{keyName}");
            }

            _b.ResolveLabel(noConflict);
        }

        private void EmitUniqueConflicts(int skipLabel)
        {
            if (!ProbesUniqueIndexes)
                return;

            for (int i = 0; i < _openIndexes.Count; i++)
            {
                var index = _openIndexes[i];
                if (!index.Unique || !_maintained[i])
                    continue;

                int keyCount = index.Columns.Count;
                int notInIndex = EmitSkipUnlessRowInIndex(index, _newBase, _ctx, _table, _upd.Table);
                int keyReg = EmitIndexKeyFromRow(index, _newBase, _columnCount, _newRowid, _ctx, _table, _upd.Table);
                int conflict = _b.MakeLabel();
                int next = _b.MakeLabel();
                int probe = _b.AddOp4Int(Opcode.IdxConflict, UpdateIndexCursorBase + i, conflict, keyReg, keyCount);
                _b.Vdbe.AOp[probe].P5 = VdbeOpFlags.IdxConflictStoresRowid;
                _b.AddOp2(Opcode.Goto, 0, next);
                _b.ResolveLabel(conflict);
                _b.AddOp3(Opcode.Eq, keyReg + keyCount, next, _oldRowid);
                if (Mode == ConflictClause.Ignore)
                {
                    _b.AddOp2(Opcode.Goto, 0, skipLabel);
                }
                else if (Mode == ConflictClause.Replace)
                {
                    _b.AddOp3(Opcode.NotExists, UpdateTableCursor, next, keyReg + keyCount);
                    EmitDeleteCurrentRow(keyReg + keyCount);
                }
                else
                {
                    _b.AddOp4Str(Opcode.Halt, VdbeExecutor.UniqueConstraintCode(index), HaltAction(), 0,
                        VdbeExecutor.UniqueConstraintMessage(index));
                }

                _b.ResolveLabel(next);
                if (notInIndex >= 0)
                    _b.JumpHere(notInIndex);
            }
        }

        private void EmitDeleteCurrentRow(int rowidReg)
        {
            int victimBase = _ctx.AllocTemp(Math.Max(_columnCount, 1));
            int victimRowid = _ctx.AllocTemp();
            _b.AddOp2(Opcode.SCopy, rowidReg, victimRowid);
            for (int ci = 0; ci < _columnCount; ci++)
            {
                if (ci == _rowidAlias)
                    _b.AddOp2(Opcode.SCopy, victimRowid, victimBase + ci);
                else
                    ExprCompiler.EmitTableColumnRead(_b, UpdateTableCursor, ci, _table, victimBase + ci);
            }

            EmitIndexWrites(Opcode.IdxDelete, victimBase, victimRowid, maintainedOnly: false);
            int delete = _b.AddOp2(Opcode.Delete, UpdateTableCursor, 0);
            _b.Vdbe.AOp[delete].P5 = VdbeOpFlags.DeleteWithoutChangeCount;
        }

        private void EmitTableWrite()
        {
            if (!MovesRows)
            {
                EmitPositionedUpdateInsert(_b, UpdateTableCursor, _record, _newRowid);
                return;
            }

            int inPlace = _b.MakeLabel();
            int written = _b.MakeLabel();
            _b.AddOp3(Opcode.Eq, _newRowid, inPlace, _oldRowid);
            int delete = _b.AddOp2(Opcode.Delete, UpdateTableCursor, 0);
            _b.Vdbe.AOp[delete].P5 = VdbeOpFlags.DeleteWithoutChangeCount;
            int insert = _b.AddOp3(Opcode.Insert, UpdateTableCursor, _record, _newRowid);
            _b.Vdbe.AOp[insert].P5 = VdbeOpFlags.InsertKeepsLastRowid;
            _b.AddOp2(Opcode.Goto, 0, written);
            _b.ResolveLabel(inPlace);
            EmitPositionedUpdateInsert(_b, UpdateTableCursor, _record, _newRowid);
            _b.ResolveLabel(written);
        }

        private void EmitIndexWrites(Opcode opcode, int rowBase, int rowidReg, bool maintainedOnly)
        {
            for (int i = 0; i < _openIndexes.Count; i++)
            {
                if (maintainedOnly && !_maintained[i])
                    continue;
                EmitIndexEntryWrite(opcode, UpdateIndexCursorBase + i, _openIndexes[i], rowBase, _columnCount,
                    rowidReg, _ctx, _table, _upd.Table);
            }
        }
    }
}
