using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private sealed class InsertCompilation
    {
        private readonly InsertStmt _ins;
        private readonly TableInfo _table;
        private readonly List<int> _targets;
        private readonly VdbeBuilder _b;
        private readonly DatabaseSchema _schema;
        private readonly int _columnCount;
        private readonly int _rowidAlias;
        private readonly int _explicitRowidPosition;
        private readonly int _baseReg;
        private readonly int _rowidReg;
        private readonly int _recordReg;
        private readonly int _explicitRowidReg;
        private readonly int _existingRowidReg;
        private readonly TableInfo? _sequence;
        private readonly int _sequenceNameReg;
        private readonly int _sequenceRowidReg;

        internal InsertCompilation(InsertStmt ins, TableInfo table, List<int> targets, VdbeBuilder b, DatabaseSchema schema)
        {
            _ins = ins;
            _table = table;
            _targets = targets;
            _b = b;
            _schema = schema;
            Context = new CompileContext { Builder = b, Schema = schema };
            Context.Tables.Add((ins.Table, table, InsertTableCursor));
            Indexes = schema.IndexesForTable(table);
            _columnCount = Math.Max(table.Columns.Count, 1);
            _rowidAlias = RowidAliasColumn(table);
            _explicitRowidPosition = targets.IndexOf(ExplicitRowidTarget);
            _baseReg = Context.AllocTemp(_columnCount);
            _rowidReg = Context.AllocTemp();
            _recordReg = Context.AllocTemp();
            _explicitRowidReg = Context.AllocTemp();
            _existingRowidReg = Context.AllocTemp();
            if (table.Autoincrement && _rowidAlias >= 0)
            {
                _sequence = AutoincrementSequence.Find(schema);
                _sequenceNameReg = Context.AllocTemp(2);
                _sequenceRowidReg = Context.AllocTemp();
            }
        }

        private int SequenceValueReg => _sequenceNameReg + 1;

        internal CompileContext Context { get; }

        internal IReadOnlyList<IndexInfo> Indexes { get; }

        private ConflictClause Mode => _ins.OnConflict;

        private bool HasUpsertUpdate => _ins.UpsertSetClauses is { Count: > 0 };

        private bool HasUpsert => _ins.UpsertDoNothing || HasUpsertUpdate;

        internal void OpenCursors()
        {
            bool attached = !string.IsNullOrEmpty(_table.Schema) &&
                            !string.Equals(_table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (_table.IsFts5 || _table.IsRTree)
                _b.AddOp4Str(Opcode.OpenWrite, InsertTableCursor, 0, 0, _ins.Table);
            else if (attached)
                _b.AddOp4Str(Opcode.OpenWrite, InsertTableCursor, _table.RootPage, 0, $"{_table.Schema}.{_ins.Table}");
            else
                _b.AddOp3(Opcode.OpenWrite, InsertTableCursor, _table.RootPage, 0);

            if (_ins.SelectSource == null && _ins.Ctes is { Count: > 0 })
                SetupDmlCtes(_ins.Ctes, Context, _b, _schema, 200);

            for (int i = 0; i < Indexes.Count; i++)
                _b.AddOp4Str(Opcode.OpenIndex, InsertIndexCursorBase + i, 0, 0, Indexes[i].Name);
            if (_sequence != null)
                AutoincrementSequence.EmitLoad(_b, _sequence, InsertSequenceCursor, _table.Name, _sequenceNameReg, _sequenceRowidReg);
        }

        internal void EmitSequenceStore()
        {
            if (_sequence != null)
                AutoincrementSequence.EmitStore(_b, InsertSequenceCursor, _sequenceNameReg, _sequenceRowidReg);
        }

        private void EmitNewRowid()
        {
            if (_sequence != null)
                EmitSequenceExhaustedCheck();
            _b.AddOp3(Opcode.NewRowid, InsertTableCursor, _rowidReg, 0);
            if (_sequence == null)
                return;
            int above = _b.MakeLabel();
            _b.AddOp3(Opcode.Gt, _rowidReg, above, SequenceValueReg);
            _b.AddOp2(Opcode.SCopy, SequenceValueReg, _rowidReg);
            _b.AddOp2(Opcode.AddImm, _rowidReg, 1);
            _b.ResolveLabel(above);
        }

        private void EmitSequenceExhaustedCheck()
        {
            int maxRowidReg = Context.AllocTemp();
            int exhausted = _b.MakeLabel();
            int available = _b.MakeLabel();
            _b.AddOp4(Opcode.Int64, 0, maxRowidReg, 0, new P4Union { I64 = long.MaxValue }, P4Type.Int64);
            _b.AddOp3(Opcode.Ge, SequenceValueReg, exhausted, maxRowidReg);
            _b.AddOp2(Opcode.Goto, 0, available);
            _b.ResolveLabel(exhausted);
            _b.AddOp4Str(Opcode.Halt, (int)ResultCode.Full, 0, 0, "database or disk is full");
            _b.ResolveLabel(available);
        }

        private void EmitSequenceAdvance()
        {
            if (_sequence == null)
                return;
            int notAbove = _b.MakeLabel();
            _b.AddOp3(Opcode.Ge, SequenceValueReg, notAbove, _rowidReg);
            _b.AddOp2(Opcode.Copy, _rowidReg, SequenceValueReg);
            _b.ResolveLabel(notAbove);
        }

        internal void EmitRow(Action<int, int> loadValue)
        {
            int rowDone = _b.MakeLabel();
            int upsertLabel = _b.MakeLabel();
            var supplied = new bool[_columnCount];

            for (int i = 0; i < _columnCount; i++)
                _b.AddOp2(Opcode.Null, 0, _baseReg + i);
            _b.AddOp2(Opcode.Null, 0, _explicitRowidReg);
            for (int position = 0; position < _targets.Count; position++)
            {
                int column = _targets[position];
                if (column == ExplicitRowidTarget)
                {
                    loadValue(position, _explicitRowidReg);
                    continue;
                }
                loadValue(position, _baseReg + column);
                supplied[column] = true;
            }

            EmitDefaultsAndGeneratedColumns(supplied);
            if (!_table.IsFts5 && !_table.IsRTree)
                ExprCompiler.EmitStorageAffinity(_b, _table, _baseReg, _columnCount);
            if (_table.IsStrict)
                EmitStrictTypeChecks(_table, _baseReg, _b);
            EmitRowid();
            EmitNotNullAndCheckConstraints(rowDone);
            EmitPrimaryKeyConflict(rowDone, upsertLabel);
            EmitUniqueConflicts(rowDone, upsertLabel);

            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Insert, TriggerTiming.Before, _schema, _b,
                newRowBase: _baseReg, nCols: _columnCount);
            _b.AddOp3(Opcode.MakeRecord, _baseReg, _columnCount, _recordReg);
            _b.AddOp3(Opcode.Insert, InsertTableCursor, _recordReg, _rowidReg);
            EmitSequenceAdvance();
            EmitIndexWrites(Opcode.IdxInsert, _baseReg, _rowidReg);
            if (_schema.ForeignKeysEnabled && _table.ForeignKeys.Count > 0)
                new ForeignKeyEmitter(_b, Context, _schema).EmitChildChecks(_table, _baseReg, null);
            if (_ins.Returning is { Count: > 0 })
                EmitReturningFromRegs(_ins.Returning, _baseReg, _columnCount, _rowidReg, _table, Context, _b);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Insert, TriggerTiming.After, _schema, _b,
                newRowBase: _baseReg, nCols: _columnCount);

            if (HasUpsertUpdate)
            {
                _b.AddOp2(Opcode.Goto, 0, rowDone);
                _b.ResolveLabel(upsertLabel);
                EmitUpsertUpdate(rowDone);
            }
            _b.ResolveLabel(rowDone);
        }

        private void EmitDefaultsAndGeneratedColumns(bool[] supplied)
        {
            var rowCtx = RowContext(_baseReg);
            for (int i = 0; i < _table.Columns.Count; i++)
            {
                var column = _table.Columns[i];
                if (column.DefaultExpr != null && !column.IsGenerated && !supplied[i])
                    ExprCompiler.Compile(column.DefaultExpr, _baseReg + i, rowCtx);
            }

            for (int i = 0; i < _table.Columns.Count; i++)
            {
                var column = _table.Columns[i];
                if (column.IsGenerated && column.IsStored && column.GeneratedExpr != null)
                    ExprCompiler.Compile(column.GeneratedExpr, _baseReg + i, rowCtx);
            }
        }

        private CompileContext RowContext(int baseReg)
        {
            var rowCtx = new CompileContext
            {
                Builder = _b,
                Schema = _schema,
                RowBaseReg = baseReg,
                RowTable = _table,
                RowTableName = _ins.Table,
            };
            rowCtx.Tables.Add((_ins.Table, _table, InsertTableCursor));
            return rowCtx;
        }

        private bool RowidComesFromValue => _explicitRowidPosition >= 0 || _rowidAlias >= 0;

        private void EmitRowid()
        {
            if (!RowidComesFromValue)
            {
                EmitNewRowid();
                return;
            }

            int source = _explicitRowidPosition >= 0 ? _explicitRowidReg : _baseReg + _rowidAlias;
            int newRowid = _b.MakeLabel();
            int mismatch = _b.MakeLabel();
            int done = _b.MakeLabel();
            _b.AddOp2(Opcode.IsNull, source, newRowid);
            _b.AddOp2(Opcode.SCopy, source, _rowidReg);
            _b.AddOp2(Opcode.MustBeInt, _rowidReg, mismatch);
            _b.AddOp2(Opcode.Goto, 0, done);
            _b.ResolveLabel(mismatch);
            _b.AddOp4Str(Opcode.Halt, (int)ResultCode.Mismatch, 0, 0, "datatype mismatch");
            _b.ResolveLabel(newRowid);
            EmitNewRowid();
            _b.ResolveLabel(done);
            if (_rowidAlias >= 0)
                _b.AddOp2(Opcode.SCopy, _rowidReg, _baseReg + _rowidAlias);
        }

        private void EmitNotNullAndCheckConstraints(int rowDone)
        {
            if (Mode == ConflictClause.Ignore)
            {
                EmitCheckConstraints(_table, _baseReg, _ins.Table, Context, _b, _schema,
                    ConstraintAction.Abort, rowDone);
                return;
            }

            if (Mode == ConflictClause.Replace)
                EmitNotNullDefaults();
            EmitCheckConstraints(_table, _baseReg, _ins.Table, Context, _b, _schema, HaltAction());
        }

        private void EmitNotNullDefaults()
        {
            var rowCtx = RowContext(_baseReg);
            for (int i = 0; i < _table.Columns.Count; i++)
            {
                var column = _table.Columns[i];
                if (!column.NotNull || column.IsGenerated || column.DefaultExpr == null)
                    continue;
                int present = _b.MakeLabel();
                _b.AddOp2(Opcode.NotNull, _baseReg + i, present);
                ExprCompiler.Compile(column.DefaultExpr, _baseReg + i, rowCtx);
                _b.ResolveLabel(present);
            }
        }

        private int HaltAction() => Mode switch
        {
            ConflictClause.Fail => ConstraintAction.Fail,
            ConflictClause.Rollback => ConstraintAction.Rollback,
            _ => ConstraintAction.Abort,
        };

        private bool UpsertCovers(IReadOnlyList<string> columns)
        {
            if (!HasUpsert)
                return false;
            var target = _ins.UpsertConflictCols;
            if (target == null || target.Count == 0)
                return true;
            if (target.Count != columns.Count)
                return false;
            foreach (string column in columns)
            {
                bool found = false;
                foreach (string name in target)
                {
                    if (string.Equals(name, column, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                    return false;
            }

            return true;
        }

        private void EmitPrimaryKeyConflict(int rowDone, int upsertLabel)
        {
            if (!RowidComesFromValue || _table.IsFts5 || _table.IsRTree)
                return;

            string keyName = _rowidAlias >= 0 ? _table.Columns[_rowidAlias].Name : "rowid";
            int noConflict = _b.MakeLabel();
            _b.AddOp3(Opcode.NotFound, InsertTableCursor, noConflict, _rowidReg);
            if (UpsertCovers(new[] { keyName }))
            {
                if (_ins.UpsertDoNothing)
                {
                    _b.AddOp2(Opcode.Goto, 0, rowDone);
                }
                else
                {
                    _b.AddOp2(Opcode.SCopy, _rowidReg, _existingRowidReg);
                    _b.AddOp2(Opcode.Goto, 0, upsertLabel);
                }
            }
            else if (Mode == ConflictClause.Ignore)
            {
                _b.AddOp2(Opcode.Goto, 0, rowDone);
            }
            else if (Mode == ConflictClause.Replace)
            {
                EmitDeleteCurrentRow(_rowidReg);
            }
            else
            {
                int code = _rowidAlias >= 0 ? ExtendedResultCode.ConstraintPrimaryKey : ExtendedResultCode.ConstraintRowId;
                _b.AddOp4Str(Opcode.Halt, code, HaltAction(), 0, $"UNIQUE constraint failed: {_ins.Table}.{keyName}");
            }
            _b.ResolveLabel(noConflict);
        }

        private void EmitUniqueConflicts(int rowDone, int upsertLabel)
        {
            for (int i = 0; i < Indexes.Count; i++)
            {
                var index = Indexes[i];
                if (!index.Unique)
                    continue;
                bool covered = UpsertCovers(index.Columns);
                if (!covered && Mode is not (ConflictClause.Ignore or ConflictClause.Replace or ConflictClause.Fail or ConflictClause.Rollback))
                    continue;

                int keyCount = index.Columns.Count;
                int notInIndex = EmitSkipUnlessRowInIndex(index, _baseReg, Context, _table, _ins.Table);
                int keyReg = EmitIndexKeyFromRow(index, _baseReg, _columnCount, _rowidReg, Context, _table, _ins.Table);
                int conflict = _b.MakeLabel();
                int next = _b.MakeLabel();
                int probe = _b.AddOp4Int(Opcode.IdxConflict, InsertIndexCursorBase + i, conflict, keyReg, keyCount);
                _b.Vdbe.AOp[probe].P5 = VdbeOpFlags.IdxConflictStoresRowid;
                _b.AddOp2(Opcode.Goto, 0, next);
                _b.ResolveLabel(conflict);
                if (covered && _ins.UpsertDoNothing)
                {
                    _b.AddOp2(Opcode.Goto, 0, rowDone);
                }
                else if (covered)
                {
                    _b.AddOp2(Opcode.SCopy, keyReg + keyCount, _existingRowidReg);
                    _b.AddOp2(Opcode.Goto, 0, upsertLabel);
                }
                else if (Mode == ConflictClause.Ignore)
                {
                    _b.AddOp2(Opcode.Goto, 0, rowDone);
                }
                else if (Mode == ConflictClause.Replace)
                {
                    _b.AddOp3(Opcode.NotExists, InsertTableCursor, next, keyReg + keyCount);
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
            int oldBase = Context.AllocTemp(_columnCount);
            int oldRowid = Context.AllocTemp();
            _b.AddOp2(Opcode.SCopy, rowidReg, oldRowid);
            EmitStoredRowRead(oldBase, oldRowid);
            EmitIndexWrites(Opcode.IdxDelete, oldBase, oldRowid);
            int delete = _b.AddOp2(Opcode.Delete, InsertTableCursor, 0);
            _b.Vdbe.AOp[delete].P5 = VdbeOpFlags.DeleteWithoutChangeCount;
        }

        private void EmitStoredRowRead(int baseReg, int rowidReg)
        {
            for (int i = 0; i < _table.Columns.Count; i++)
            {
                if (i == _rowidAlias)
                    _b.AddOp2(Opcode.SCopy, rowidReg, baseReg + i);
                else
                    ExprCompiler.EmitTableColumnRead(_b, InsertTableCursor, i, _table, baseReg + i);
            }
        }

        private void EmitIndexWrites(Opcode opcode, int baseReg, int rowidReg)
        {
            for (int i = 0; i < Indexes.Count; i++)
                EmitIndexEntryWrite(opcode, InsertIndexCursorBase + i, Indexes[i], baseReg, _columnCount, rowidReg, Context, _table, _ins.Table);
        }

        private void EmitUpsertUpdate(int rowDone)
        {
            _b.AddOp3(Opcode.NotExists, InsertTableCursor, rowDone, _existingRowidReg);
            if (_ins.UpsertConflictWhere != null)
            {
                int whereReg = Context.AllocTemp();
                ExprCompiler.Compile(_ins.UpsertConflictWhere, whereReg, Context);
                _b.AddOp2(Opcode.IfNot, whereReg, rowDone);
            }

            int updateBase = Context.AllocTemp(_columnCount);
            int updateRecord = Context.AllocTemp();
            EmitStoredRowRead(updateBase, _existingRowidReg);

            var excludedCtx = new CompileContext(Context) { RowBaseReg = _baseReg, RowTable = _table, RowTableName = "excluded", RowRequiresQualifier = true };
            if (_ins.UpsertDoUpdateWhere != null)
            {
                int whereReg = excludedCtx.AllocTemp();
                ExprCompiler.Compile(_ins.UpsertDoUpdateWhere, whereReg, excludedCtx);
                _b.AddOp2(Opcode.IfNot, whereReg, rowDone);
            }

            var sets = _ins.UpsertSetClauses!;
            int valuesReg = Context.AllocTemp(sets.Count);
            for (int i = 0; i < sets.Count; i++)
                ExprCompiler.Compile(sets[i].Val, valuesReg + i, excludedCtx);
            int rowidSet = -1;
            for (int i = 0; i < sets.Count; i++)
            {
                int column = _table.ColumnIndex(sets[i].Col);
                if ((column >= 0 && column == _rowidAlias) || (column < 0 && IsRowidName(sets[i].Col)))
                    rowidSet = i;
            }

            int updatedRowid = _existingRowidReg;
            if (rowidSet >= 0)
                updatedRowid = EmitUpsertNewRowid(valuesReg + rowidSet, rowDone);
            EmitIndexWrites(Opcode.IdxDelete, updateBase, _existingRowidReg);
            for (int i = 0; i < sets.Count; i++)
            {
                int column = _table.ColumnIndex(sets[i].Col);
                if (column >= 0)
                    _b.AddOp2(Opcode.SCopy, valuesReg + i, updateBase + column);
            }
            ExprCompiler.EmitStorageAffinity(_b, _table, updateBase, _columnCount);

            if (_rowidAlias >= 0)
                _b.AddOp2(Opcode.SCopy, updatedRowid, updateBase + _rowidAlias);
            _b.AddOp3(Opcode.MakeRecord, updateBase, _columnCount, updateRecord);
            if (rowidSet >= 0)
                EmitUpsertMove(updatedRowid, updateRecord);
            else
                EmitUpsertRewrite(updateRecord);
            EmitIndexWrites(Opcode.IdxInsert, updateBase, updatedRowid);
            if (_ins.Returning is { Count: > 0 })
                EmitReturningFromRegs(_ins.Returning, updateBase, _columnCount, updatedRowid, _table, Context, _b);
        }

        private int EmitUpsertNewRowid(int valueReg, int rowDone)
        {
            int newRowid = Context.AllocTemp();
            int isInteger = _b.MakeLabel();
            int noConflict = _b.MakeLabel();
            _b.AddOp2(Opcode.SCopy, valueReg, newRowid);
            int check = _b.AddOp2(Opcode.MustBeInt, newRowid, 0);
            _b.AddOp2(Opcode.Goto, 0, isInteger);
            _b.JumpHere(check);
            _b.AddOp4Str(Opcode.Halt, (int)ResultCode.Mismatch, 0, 0, "datatype mismatch");
            _b.ResolveLabel(isInteger);
            _b.AddOp3(Opcode.Eq, newRowid, noConflict, _existingRowidReg);
            _b.AddOp3(Opcode.NotExists, InsertTableCursor, noConflict, newRowid);
            string keyName = _rowidAlias >= 0 ? _table.Columns[_rowidAlias].Name : "rowid";
            int code = _rowidAlias >= 0 ? ExtendedResultCode.ConstraintPrimaryKey : ExtendedResultCode.ConstraintRowId;
            _b.AddOp4Str(Opcode.Halt, code, ConstraintAction.Abort, 0, $"UNIQUE constraint failed: {_ins.Table}.{keyName}");
            _b.ResolveLabel(noConflict);
            _b.AddOp3(Opcode.NotExists, InsertTableCursor, rowDone, _existingRowidReg);
            return newRowid;
        }

        private void EmitUpsertMove(int newRowid, int record)
        {
            int inPlace = _b.MakeLabel();
            int written = _b.MakeLabel();
            _b.AddOp3(Opcode.Eq, newRowid, inPlace, _existingRowidReg);
            int delete = _b.AddOp2(Opcode.Delete, InsertTableCursor, 0);
            _b.Vdbe.AOp[delete].P5 = VdbeOpFlags.DeleteWithoutChangeCount;
            int insert = _b.AddOp3(Opcode.Insert, InsertTableCursor, record, newRowid);
            _b.Vdbe.AOp[insert].P5 = VdbeOpFlags.InsertKeepsLastRowid;
            _b.AddOp2(Opcode.Goto, 0, written);
            _b.ResolveLabel(inPlace);
            EmitUpsertRewrite(record);
            _b.ResolveLabel(written);
        }

        private void EmitUpsertRewrite(int record)
        {
            int insert = _b.AddOp3(Opcode.Insert, InsertTableCursor, record, _existingRowidReg);
            _b.Vdbe.AOp[insert].P5 = VdbeOpFlags.InsertKeepsLastRowid;
        }
    }
}
