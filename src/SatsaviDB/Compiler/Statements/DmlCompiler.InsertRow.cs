using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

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
        private readonly ReplacedRowEmitter? _replacedRows;

        internal InsertCompilation(InsertStmt ins, TableInfo table, List<int> targets, VdbeBuilder b, DatabaseSchema schema)
        {
            _ins = ins;
            _table = table;
            _targets = targets;
            _b = b;
            _schema = schema;
            Context = new CompileContext { Builder = b, Schema = schema };
            Context.Tables.Add((ins.Alias ?? ins.Table, table, InsertTableCursor));
            Indexes = schema.IndexesForTable(table);
            _columnCount = Math.Max(table.Columns.Count, 1);
            _rowidAlias = RowidAliasColumn(table);
            _explicitRowidPosition = targets.IndexOf(ExplicitRowidTarget);
            _baseReg = Context.AllocTemp(_columnCount);
            _rowidReg = Context.AllocTemp();
            _recordReg = Context.AllocTemp();
            _explicitRowidReg = Context.AllocTemp();
            _existingRowidReg = Context.AllocTemp();
            if (ins.OnConflict == ConflictClause.Replace)
            {
                _replacedRows = new ReplacedRowEmitter(table, ins.Table, b, Context, schema, InsertTableCursor,
                    (rowBase, rowidReg) => EmitIndexWrites(Opcode.IdxDelete, rowBase, rowidReg));
            }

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
                            !SqlIdentifier.Equals(_table.Schema, "main");
            if (_table.IsFts5 || _table.IsRTree)
                _b.AddOp4Str(Opcode.OpenWrite, InsertTableCursor, 0, 0, _ins.Table);
            else if (attached)
                _b.AddOp4Str(Opcode.OpenWrite, InsertTableCursor, _table.RootPage, 0, $"{_table.Schema}.{_ins.Table}");
            else
                _b.AddOp3(Opcode.OpenWrite, InsertTableCursor, _table.RootPage, 0);

            if (_ins.SelectSource == null && _ins.Ctes is { Count: > 0 })
                SetupDmlCtes(_ins.Ctes, [], Context, _b, _schema, 200);

            for (int i = 0; i < Indexes.Count; i++)
                _b.AddOp4Str(Opcode.OpenIndex, InsertIndexCursorBase + i, 0, 0, Indexes[i].Name);
            if (_sequence != null)
                AutoincrementSequence.EmitLoad(_b, _sequence, InsertSequenceCursor, CatalogWriter.NameOf(_table), _sequenceNameReg, _sequenceRowidReg);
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
                if (column == IgnoredTarget)
                    continue;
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
            EmitBeforeTriggers(rowDone);
            EmitRowid();
            EmitSequenceAdvance();
            EmitGeneratedColumns(_table, _baseReg, _ins.Table, Context, virtualOnly: false);
            EmitNotNullAndCheckConstraints(rowDone);
            bool targetsIndex = HasUpsert && HasUpsertTarget(_ins) && Indexes.Any(index => index.Unique && UpsertCovers(index));
            if (targetsIndex)
                EmitUniqueConflicts(rowDone, upsertLabel, coveredByUpsert: true);
            EmitPrimaryKeyConflict(rowDone, upsertLabel);
            EmitUniqueConflicts(rowDone, upsertLabel, coveredByUpsert: targetsIndex ? false : null);

            EmitStoredRecord(_table, _baseReg, _columnCount, _recordReg, Context);
            int insertAddr = _b.AddOp3(Opcode.Insert, InsertTableCursor, _recordReg, _rowidReg);
            if (!_table.WithoutRowid)
                _b.Vdbe.AOp[insertAddr].P5 = VdbeOpFlags.InsertSetsLastRowid;
            EmitIndexWrites(Opcode.IdxInsert, _baseReg, _rowidReg);
            if (_schema.ForeignKeysEnabled && _table.ForeignKeys.Count > 0)
                new ForeignKeyEmitter(_b, Context, _schema).EmitChildChecks(_table, _baseReg, null);
            _replacedRows?.EmitNoActionChecks(_baseReg);
            if (_ins.Returning is { Count: > 0 })
                EmitReturningFromRegs(_ins.Returning, _baseReg, _columnCount, _rowidReg, _table, Context, _b);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Insert, TriggerTiming.After, _schema, _b, rowDone,
                newRowBase: _baseReg, nCols: _columnCount, conflict: _ins.OnConflict);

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

        private void EmitBeforeTriggers(int rowDone)
        {
            if (!_schema.TriggersForTable(_table, TriggerEvent.Insert, TriggerTiming.Before).Any())
                return;

            int triggerRow = Context.AllocTemp(_columnCount);
            for (int i = 0; i < _columnCount; i++)
                _b.AddOp2(Opcode.SCopy, _baseReg + i, triggerRow + i);
            if (RowidComesFromValue)
            {
                int rowid = _rowidAlias >= 0 ? triggerRow + _rowidAlias : Context.AllocTemp();
                EmitTriggerRowid(rowid);
                EmitIntegerCheck(rowid);
            }
            else if (_rowidAlias >= 0)
            {
                EmitTriggerRowid(triggerRow + _rowidAlias);
            }
            EmitGeneratedColumns(_table, triggerRow, _ins.Table, Context, virtualOnly: false);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Insert, TriggerTiming.Before, _schema, _b, rowDone,
                newRowBase: triggerRow, nCols: _columnCount, conflict: _ins.OnConflict);
        }

        private void EmitTriggerRowid(int aliasReg)
        {
            int supplied = _b.MakeLabel();
            if (_explicitRowidPosition >= 0)
                _b.AddOp2(Opcode.SCopy, _explicitRowidReg, aliasReg);
            _b.AddOp2(Opcode.NotNull, aliasReg, supplied);
            _b.AddOp2(Opcode.Integer, -1, aliasReg);
            _b.ResolveLabel(supplied);
        }

        private bool RowidComesFromValue => _explicitRowidPosition >= 0 || _rowidAlias >= 0;

        private void EmitIntegerCheck(int register)
        {
            int mismatch = _b.MakeLabel();
            int valid = _b.MakeLabel();
            _b.AddOp2(Opcode.MustBeInt, register, mismatch);
            _b.AddOp2(Opcode.Goto, 0, valid);
            _b.ResolveLabel(mismatch);
            _b.AddOp4Str(Opcode.Halt, (int)ResultCode.Mismatch, 0, 0, "datatype mismatch");
            _b.ResolveLabel(valid);
        }

        private void EmitRowid()
        {
            if (!RowidComesFromValue)
            {
                EmitNewRowid();
                return;
            }

            int source = _explicitRowidPosition >= 0 ? _explicitRowidReg : _baseReg + _rowidAlias;
            int newRowid = _b.MakeLabel();
            int done = _b.MakeLabel();
            _b.AddOp2(Opcode.IsNull, source, newRowid);
            _b.AddOp2(Opcode.SCopy, source, _rowidReg);
            EmitIntegerCheck(_rowidReg);
            _b.AddOp2(Opcode.Goto, 0, done);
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

        private bool UpsertCoversRowid(string keyName)
            => HasUpsert && (!HasUpsertTarget(_ins) || UpsertTargetIsRowid(_ins, keyName));

        private bool UpsertCovers(IndexInfo index)
            => HasUpsert && (!HasUpsertTarget(_ins) || UpsertTargetIsIndex(_ins, index));

        private void EmitPrimaryKeyConflict(int rowDone, int upsertLabel)
        {
            if (!RowidComesFromValue)
                return;

            string keyName = _rowidAlias >= 0 ? _table.Columns[_rowidAlias].Name : "rowid";
            int noConflict = _b.MakeLabel();
            var replacedRow = _replacedRows?.BeginSite();
            _b.AddOp3(Opcode.NotFound, InsertTableCursor, noConflict, _rowidReg);
            if (UpsertCoversRowid(keyName))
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
                _replacedRows!.EmitDelete(replacedRow!.Value, _rowidReg);
            }
            else
            {
                _b.AddOp4Str(Opcode.Halt, RowidConflictCode(_table), HaltAction(), 0,
                    _table.IsFts5 ? "constraint failed" : $"UNIQUE constraint failed: {_table.Name}.{keyName}");
            }
            _b.ResolveLabel(noConflict);
        }

        private void EmitUniqueConflicts(int rowDone, int upsertLabel, bool? coveredByUpsert)
        {
            for (int i = 0; i < Indexes.Count; i++)
            {
                var index = Indexes[i];
                if (!index.Unique)
                    continue;
                bool covered = UpsertCovers(index);
                if (coveredByUpsert != null && covered != coveredByUpsert)
                    continue;
                if (!covered && Mode is not (ConflictClause.Ignore or ConflictClause.Replace or ConflictClause.Fail or ConflictClause.Rollback))
                    continue;

                int keyCount = index.Columns.Count;
                var replacedRow = _replacedRows?.BeginSite();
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
                    _replacedRows!.EmitDelete(replacedRow!.Value, keyReg + keyCount);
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

        private void EmitIndexWrites(Opcode opcode, int baseReg, int rowidReg)
        {
            for (int i = 0; i < Indexes.Count; i++)
                EmitIndexEntryWrite(opcode, InsertIndexCursorBase + i, Indexes[i], baseReg, _columnCount, rowidReg, Context, _table, _ins.Table);
        }

        private void EmitUpsertUpdate(int rowDone)
        {
            _b.AddOp3(Opcode.NotExists, InsertTableCursor, rowDone, _existingRowidReg);
            var excludedCtx = new CompileContext(Context)
            {
                RowBaseReg = _baseReg,
                RowTable = _table,
                RowTableName = "excluded",
                RowRequiresQualifier = true,
            };
            EmitSkipUnlessTrue(_ins.UpsertDoUpdateWhere, excludedCtx, rowDone);

            var update = new UpdateStmt
            {
                Table = _ins.Table,
                Schema = _ins.Schema,
                Sets = _ins.UpsertSetClauses!,
                Returning = _ins.Returning,
            };
            var updatedColumns = new string[update.Sets.Count];
            for (int i = 0; i < updatedColumns.Length; i++)
                updatedColumns[i] = update.Sets[i].Col;
            int setValues = Context.AllocTemp(update.Sets.Count);
            for (int i = 0; i < update.Sets.Count; i++)
                ExprCompiler.Compile(update.Sets[i].Val, setValues + i, excludedCtx);

            var row = new UpdateRowCompilation(update, _table, _b, Context, _schema, updatedColumns,
                new SharedRowCursors(InsertTableCursor, InsertIndexCursorBase, Indexes));
            row.AllocateRegisters();
            row.EmitRow(rowDone, setValues);
        }

        private void EmitSkipUnlessTrue(Expr? condition, CompileContext context, int skipLabel)
        {
            if (condition == null)
                return;
            int conditionReg = context.AllocTemp();
            ExprCompiler.Compile(condition, conditionReg, context);
            _b.AddOp2(Opcode.IfNot, conditionReg, skipLabel);
        }
    }
}
