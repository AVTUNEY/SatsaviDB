using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private const int UpdateTableCursor = 0;
    private const int UpdateIndexCursorBase = 100;
    private const int RowidSetTarget = -2;

    private sealed record SharedRowCursors(int TableCursor, int IndexCursorBase, IReadOnlyList<IndexInfo> Indexes);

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
        private readonly int _tableCursor;
        private readonly IReadOnlyList<IndexInfo>? _sharedIndexes;
        private readonly int _indexCursorBase;
        private readonly ReplacedRowEmitter? _replacedRows;
        private int _oldBase;
        private int _newBase;
        private int _valueBase;
        private int _oldRowid;
        private int _newRowid;
        private int _record;

        internal UpdateRowCompilation(UpdateStmt upd, TableInfo table, VdbeBuilder b, CompileContext ctx,
            DatabaseSchema schema, string[] updatedColumns, SharedRowCursors? sharedCursors = null)
        {
            _tableCursor = sharedCursors?.TableCursor ?? UpdateTableCursor;
            _sharedIndexes = sharedCursors?.Indexes;
            _indexCursorBase = sharedCursors?.IndexCursorBase ?? UpdateIndexCursorBase;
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
            if (DeletesConflictingRows)
            {
                _replacedRows = new ReplacedRowEmitter(table, upd.Table, b, ctx, schema, _tableCursor,
                    (rowBase, rowidReg) => EmitIndexWrites(Opcode.IdxDelete, rowBase, rowidReg, maintainedOnly: false));
            }
        }

        private int IndexCursor(int openIndex)
        {
            if (_sharedIndexes == null)
                return _indexCursorBase + openIndex;
            for (int i = 0; i < _sharedIndexes.Count; i++)
            {
                if (ReferenceEquals(_sharedIndexes[i], _openIndexes[openIndex]))
                    return _indexCursorBase + i;
            }

            throw new InvalidOperationException($"Index {_openIndexes[openIndex].Name} is not open.");
        }

        internal bool MovesRows => _rowidSet >= 0;

        internal bool NeedsTwoPass => MovesRows || DeletesConflictingRows || RunsNestedStatements ||
                                      DerivedTableMerge.ContainsSubquery(_upd.Where);

        private bool RunsNestedStatements
            => _foreignKeys != null || _schema.HasTriggerForTable(_table, TriggerEvent.Update);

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

        private ConflictClause RowidConflict => EffectiveConflict(Mode, _table.RowidConflict);

        private bool ProbesUniqueIndexes => Mode is ConflictClause.Ignore or ConflictClause.Replace
            or ConflictClause.Fail or ConflictClause.Rollback || _foreignKeys != null ||
            (Mode == ConflictClause.None && DeclaresConflicts(_table, _openIndexes));

        private bool MayReplaceRows => ReplacesOnConflict(Mode, _table, _schema.IndexesForTable(_table));

        private bool DeletesConflictingRows
        {
            get
            {
                if (MovesRows && RowidConflict == ConflictClause.Replace)
                    return true;
                for (int i = 0; i < _openIndexes.Count; i++)
                {
                    if (_maintained[i] && _openIndexes[i].Unique &&
                        EffectiveConflict(Mode, _openIndexes[i].Conflict) == ConflictClause.Replace)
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
            bool mayReplaceRows = MayReplaceRows;
            bool rowMayChangeFirst = mayReplaceRows ||
                _schema.TriggersForTable(_table, TriggerEvent.Update, TriggerTiming.Before).Any();
            var changed = new HashSet<string>(SqlIdentifier.Comparer);
            for (int i = 0; i < _upd.Sets.Count; i++)
            {
                if (rowMayChangeFirst || !IsIdentityColumnAssignment(_upd, _upd.Sets[i].Col, _upd.Sets[i].Val))
                    changed.Add(_upd.Sets[i].Col);
            }
            AddDependentGeneratedColumns(_table, changed);

            bool openAll = MovesRows || mayReplaceRows;
            foreach (var index in _schema.IndexesForTable(_table))
            {
                bool maintained = MovesRows || IndexDependsOnAnyColumn(index, changed);
                if (!maintained && !openAll)
                    continue;
                _openIndexes.Add(index);
                _maintained.Add(maintained);
            }

            if (mayReplaceRows && !DeletesConflictingRows)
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
                if (_maintained[i] && SqlIdentifier.Equals(_openIndexes[i].Name, indexName))
                    return true;
            }

            return false;
        }

        internal void OpenIndexes()
        {
            for (int i = 0; i < _openIndexes.Count; i++)
                _b.AddOp4Str(Opcode.OpenIndex, IndexCursor(i), 0, 0, _openIndexes[i].Name);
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
            _b.AddOp2(Opcode.Rowid, _tableCursor, _oldRowid);
            for (int ci = 0; ci < _columnCount; ci++)
            {
                if (ci == _rowidAlias)
                    _b.AddOp2(Opcode.SCopy, _oldRowid, _oldBase + ci);
                else
                    ExprCompiler.EmitTableColumnRead(_b, _tableCursor, ci, _table, _oldBase + ci);
            }

            EmitGeneratedColumns(_table, _oldBase, _upd.Table, _ctx, virtualOnly: true);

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

            EmitNewRowid(skipLabel);
            ExprCompiler.EmitStorageAffinity(_b, _table, _newBase, _columnCount);
            EmitGeneratedColumns(_table, _newBase, _upd.Table, _ctx, virtualOnly: false);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Update, TriggerTiming.Before, _schema, _b, skipLabel,
                newRowBase: _newBase, nCols: _columnCount, oldRowBase: _oldBase, updatedCols: _updatedColumns, conflict: _upd.OnConflict,
                newRowidReg: _newRowid, oldRowidReg: _oldRowid);
            if (_hasBeforeTriggers)
            {
                _b.AddOp3(Opcode.NotExists, _tableCursor, skipLabel, _oldRowid);
                EmitReloadOfUnassignedColumns();
            }

            EmitNotNullAndCheckConstraints(skipLabel);
            if (_table.IsStrict)
                EmitStrictTypeChecks(_table, _newBase, _b);
            bool checksRowidLast = ChecksRowidAfterIndexes(Mode, _table);
            if (!checksRowidLast)
                EmitRowidConflict(skipLabel);
            EmitUniqueConflicts(skipLabel);
            if (checksRowidLast)
                EmitRowidConflict(skipLabel);
            _foreignKeys?.EmitParentRestrictChecks(_table, _oldBase, _newBase, restrictOnly: true, onDelete: false,
                _foreignKeyColumns);
            if (MovesRows || DeletesConflictingRows)
                _b.AddOp3(Opcode.NotExists, _tableCursor, skipLabel, _oldRowid);

            EmitIndexWrites(Opcode.IdxDelete, EmitCurrentRowForIndexDeletes(), _oldRowid, maintainedOnly: true);
            EmitStoredRecord(_table, _newBase, _columnCount, _record, _ctx);
            EmitTableWrite();
            EmitIndexWrites(Opcode.IdxInsert, _newBase, _newRowid, maintainedOnly: true);

            if (_foreignKeys != null)
            {
                _foreignKeys.EmitChildChecks(_table, _newBase, _updatedColumns);
                _foreignKeys.EmitParentActions(_table, _oldBase, _newBase, onDelete: false, _foreignKeyColumns);
                _foreignKeys.EmitParentRestrictChecks(_table, _oldBase, _newBase, restrictOnly: false, onDelete: false,
                    _foreignKeyColumns);
                _replacedRows?.EmitNoActionChecks(_newBase);
            }

            if (_upd.Returning is { Count: > 0 })
                EmitReturningFromRegs(_upd.Returning, _newBase, _columnCount, _newRowid, _table, _ctx, _b);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Update, TriggerTiming.After, _schema, _b, skipLabel,
                newRowBase: _newBase, nCols: _columnCount, oldRowBase: _oldBase, updatedCols: _updatedColumns, conflict: _upd.OnConflict,
                newRowidReg: _newRowid, oldRowidReg: _oldRowid);
        }

        private void EmitNewRowid(int skipLabel)
        {
            if (!MovesRows)
            {
                _b.AddOp2(Opcode.SCopy, _oldRowid, _newRowid);
                return;
            }

            int isInteger = _b.MakeLabel();
            _b.AddOp2(Opcode.SCopy, _valueBase + _rowidSet, _newRowid);
            if (_table.WithoutRowid)
                EmitMissingKeyCheck(skipLabel);
            int check = _b.AddOp2(Opcode.MustBeInt, _newRowid, 0);
            _b.AddOp2(Opcode.Goto, 0, isInteger);
            _b.JumpHere(check);
            _b.AddOp4Str(Opcode.Halt, (int)ResultCode.Mismatch, 0, 0, "datatype mismatch");
            _b.ResolveLabel(isInteger);
            if (_rowidAlias >= 0)
                _b.AddOp2(Opcode.SCopy, _newRowid, _newBase + _rowidAlias);
        }

        private void EmitMissingKeyCheck(int skipLabel)
        {
            int present = _b.MakeLabel();
            _b.AddOp2(Opcode.NotNull, _newRowid, present);
            var key = _table.Columns[_rowidAlias];
            ConflictClause conflict = EffectiveConflict(Mode, key.NotNullConflict);
            if (conflict == ConflictClause.Ignore)
                _b.AddOp2(Opcode.Goto, 0, skipLabel);
            else
                _b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintNotNull, HaltAction(conflict), 0,
                    $"NOT NULL constraint failed: {_table.Name}.{key.Name}");
            _b.ResolveLabel(present);
        }

        private void EmitNotNullAndCheckConstraints(int skipLabel)
        {
            EmitNotNullDefaults(_table, _newBase, Mode, CreateRowContext(_ctx, _newBase, _table, _upd.Table), _b);
            EmitCheckConstraints(_table, _newBase, _upd.Table, _ctx, _b, _schema, Mode, skipLabel);
        }

        private void EmitRowidConflict(int skipLabel)
        {
            if (!MovesRows)
                return;

            int noConflict = _b.MakeLabel();
            var replacedRow = _replacedRows?.BeginSite();
            _b.AddOp3(Opcode.Eq, _newRowid, noConflict, _oldRowid);
            _b.AddOp3(Opcode.NotExists, _tableCursor, noConflict, _newRowid);
            if (RowidConflict == ConflictClause.Ignore)
            {
                _b.AddOp2(Opcode.Goto, 0, skipLabel);
            }
            else if (RowidConflict == ConflictClause.Replace)
            {
                _replacedRows!.EmitDelete(replacedRow!.Value, _newRowid);
            }
            else
            {
                string keyName = _rowidAlias >= 0 ? _table.Columns[_rowidAlias].Name : "rowid";
                int code = _rowidAlias >= 0 ? ExtendedResultCode.ConstraintPrimaryKey : ExtendedResultCode.ConstraintRowId;
                _b.AddOp4Str(Opcode.Halt, code, HaltAction(RowidConflict), 0, $"UNIQUE constraint failed: {_table.Name}.{keyName}");
            }

            _b.ResolveLabel(noConflict);
        }

        private void EmitUniqueConflicts(int skipLabel)
        {
            if (!ProbesUniqueIndexes)
                return;

            foreach (int i in ConstraintCheckOrder(_openIndexes))
            {
                var index = _openIndexes[i];
                ConflictClause action = EffectiveConflict(Mode, index.Conflict);
                if (!index.Unique || !_maintained[i])
                    continue;

                int keyCount = index.Columns.Count;
                var replacedRow = _replacedRows?.BeginSite();
                int notInIndex = EmitSkipUnlessRowInIndex(index, _newBase, _ctx, _table, _upd.Table);
                int keyReg = EmitIndexKeyFromRow(index, _newBase, _columnCount, _newRowid, _ctx, _table, _upd.Table);
                int conflict = _b.MakeLabel();
                int next = _b.MakeLabel();
                int probe = _b.AddOp4Int(Opcode.IdxConflict, IndexCursor(i), conflict, keyReg, keyCount);
                _b.Vdbe.AOp[probe].P5 = VdbeOpFlags.IdxConflictStoresRowid;
                _b.AddOp2(Opcode.Goto, 0, next);
                _b.ResolveLabel(conflict);
                _b.AddOp3(Opcode.Eq, keyReg + keyCount, next, _oldRowid);
                if (action == ConflictClause.Ignore)
                {
                    _b.AddOp2(Opcode.Goto, 0, skipLabel);
                }
                else if (action == ConflictClause.Replace)
                {
                    _b.AddOp3(Opcode.NotExists, _tableCursor, next, keyReg + keyCount);
                    _replacedRows!.EmitDelete(replacedRow!.Value, keyReg + keyCount);
                }
                else
                {
                    _b.AddOp4Str(Opcode.Halt, VdbeExecutor.UniqueConstraintCode(index), HaltAction(action), 0,
                        VdbeExecutor.UniqueConstraintMessage(index));
                }

                _b.ResolveLabel(next);
                if (notInIndex >= 0)
                    _b.JumpHere(notInIndex);
            }
        }

        private void EmitReloadOfUnassignedColumns()
        {
            for (int i = 0; i < _columnCount; i++)
            {
                if (i != _rowidAlias && Array.IndexOf(_setColumns, i) < 0 && !_table.Columns[i].IsGenerated)
                    ExprCompiler.EmitTableColumnRead(_b, _tableCursor, i, _table, _newBase + i);
            }

            ExprCompiler.EmitStorageAffinity(_b, _table, _newBase, _columnCount);
            EmitGeneratedColumns(_table, _newBase, _upd.Table, _ctx, virtualOnly: false);
        }

        private int EmitCurrentRowForIndexDeletes()
        {
            if (!_hasBeforeTriggers && _replacedRows is not { RunsNestedStatements: true })
                return _oldBase;

            int currentBase = _ctx.AllocTemp(Math.Max(_columnCount, 1));
            EmitStoredRowRead(_table, _upd.Table, _tableCursor, _oldRowid, currentBase, _ctx);
            return currentBase;
        }

        private void EmitTableWrite()
        {
            if (!MovesRows)
            {
                EmitPositionedUpdateInsert(_b, _tableCursor, _record, _newRowid);
                return;
            }

            int inPlace = _b.MakeLabel();
            int written = _b.MakeLabel();
            _b.AddOp3(Opcode.Eq, _newRowid, inPlace, _oldRowid);
            int delete = _b.AddOp2(Opcode.Delete, _tableCursor, 0);
            int insert = _b.AddOp3(Opcode.Insert, _tableCursor, _record, _newRowid);
            _b.AddOp2(Opcode.Goto, 0, written);
            _b.ResolveLabel(inPlace);
            EmitPositionedUpdateInsert(_b, _tableCursor, _record, _newRowid);
            _b.ResolveLabel(written);
        }

        private void EmitIndexWrites(Opcode opcode, int rowBase, int rowidReg, bool maintainedOnly)
        {
            foreach (int i in ConstraintCheckOrder(_openIndexes))
            {
                if (maintainedOnly && !_maintained[i])
                    continue;
                EmitIndexEntryWrite(opcode, IndexCursor(i), _openIndexes[i], rowBase, _columnCount,
                    rowidReg, _ctx, _table, _upd.Table);
            }
        }
    }
}
