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
            if (ReplacesOnConflict(ins.OnConflict, table, Indexes))
            {
                _replacedRows = new ReplacedRowEmitter(table, ins.Table, b, Context, schema, InsertTableCursor,
                    (rowBase, rowidReg) => EmitIndexWrites(Opcode.IdxDelete, rowBase, rowidReg));
            }

            if (table.Autoincrement && _rowidAlias >= 0)
            {
                _sequence = AutoincrementSequence.Find(schema, table.Schema);
                _sequenceNameReg = Context.AllocTemp(2);
                _sequenceRowidReg = Context.AllocTemp();
            }
        }

        private int SequenceValueReg => _sequenceNameReg + 1;

        internal CompileContext Context { get; }

        internal IReadOnlyList<IndexInfo> Indexes { get; }

        private ConflictClause Mode => _ins.OnConflict;

        private ConflictClause RowidConflict => EffectiveConflict(Mode, _table.RowidConflict);

        private bool ChecksRowidLast
            => ChecksRowidAfterIndexes(Mode, _table) && RowidComesFromValue && RowidUpsert == null;

        private string RowidKeyName => _rowidAlias >= 0 ? _table.Columns[_rowidAlias].Name : "rowid";


        internal void OpenCursors()
        {
            bool attached = !string.IsNullOrEmpty(_table.Schema) &&
                            !SqlIdentifier.Equals(_table.Schema, "main");
            if (_table.IsFts5 || _table.IsRTree)
                _b.AddOp4Str(Opcode.OpenWrite, InsertTableCursor, 0, 0, SchemaRouting.TableTag(_table));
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
            var upsertLabels = new int[_ins.Upserts.Count];
            for (int i = 0; i < upsertLabels.Length; i++)
                upsertLabels[i] = _b.MakeLabel();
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
            EmitKeyConflicts(rowDone, upsertLabels);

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
                newRowBase: _baseReg, nCols: _columnCount, conflict: _ins.OnConflict, newRowidReg: _rowidReg);

            for (int i = 0; i < upsertLabels.Length; i++)
            {
                if (_ins.Upserts[i].DoNothing)
                    continue;
                _b.AddOp2(Opcode.Goto, 0, rowDone);
                _b.ResolveLabel(upsertLabels[i]);
                EmitUpsertUpdate(_ins.Upserts[i], rowDone);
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
            int suppliedRowid = 0;
            if (RowidComesFromValue)
            {
                int rowid = _rowidAlias >= 0 ? triggerRow + _rowidAlias : Context.AllocTemp();
                suppliedRowid = rowid;
                EmitTriggerRowid(rowid);
                EmitIntegerCheck(rowid);
            }
            else if (_rowidAlias >= 0)
            {
                EmitTriggerRowid(triggerRow + _rowidAlias);
            }
            EmitGeneratedColumns(_table, triggerRow, _ins.Table, Context, virtualOnly: false);
            TriggerCompiler.EmitTriggers(_table, TriggerEvent.Insert, TriggerTiming.Before, _schema, _b, rowDone,
                newRowBase: triggerRow, nCols: _columnCount, conflict: _ins.OnConflict, newRowidReg: suppliedRowid);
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
            int missingKey = _b.MakeLabel();
            _b.AddOp2(Opcode.IsNull, source, _table.WithoutRowid ? missingKey : newRowid);
            _b.AddOp2(Opcode.SCopy, source, _rowidReg);
            EmitIntegerCheck(_rowidReg);
            _b.AddOp2(Opcode.Goto, 0, done);
            _b.ResolveLabel(newRowid);
            EmitNewRowid();
            _b.ResolveLabel(done);
            if (_rowidAlias >= 0)
                _b.AddOp2(Opcode.SCopy, _rowidReg, _baseReg + _rowidAlias);
            _b.ResolveLabel(missingKey);
        }

        private void EmitNotNullAndCheckConstraints(int rowDone)
        {
            EmitNotNullDefaults(_table, _baseReg, Mode, RowContext(_baseReg), _b);
            EmitCheckConstraints(_table, _baseReg, _ins.Table, Context, _b, _schema, Mode, rowDone);
        }

        private UpsertClause? RowidUpsert
            => _ins.Upserts.Find(clause => clause.Target == null || UpsertTargetIsRowid(clause, RowidKeyName));

        private UpsertClause? UpsertFor(IndexInfo index)
            => _ins.Upserts.Find(clause => clause.Target == null || UpsertTargetIsIndex(clause, index));

        private void EmitKeyConflicts(int rowDone, int[] upsertLabels)
        {
            bool checksRowid = RowidComesFromValue;
            var remaining = new List<int>(ConstraintCheckOrder(Indexes));
            foreach (UpsertClause clause in _ins.Upserts)
            {
                if (clause.Target == null)
                    break;
                if (checksRowid && ReferenceEquals(RowidUpsert, clause))
                {
                    EmitPrimaryKeyConflict(rowDone, upsertLabels);
                    checksRowid = false;
                }

                foreach (int i in remaining.FindAll(i => Indexes[i].Unique && ReferenceEquals(UpsertFor(Indexes[i]), clause)))
                {
                    EmitUniqueConflict(i, rowDone, upsertLabels);
                    remaining.Remove(i);
                }
            }

            if (checksRowid && !ChecksRowidLast)
                EmitPrimaryKeyConflict(rowDone, upsertLabels);
            foreach (int i in remaining)
                EmitUniqueConflict(i, rowDone, upsertLabels);
            if (checksRowid && ChecksRowidLast)
                EmitPrimaryKeyConflict(rowDone, upsertLabels);
        }

        private void EmitUpsertOf(UpsertClause clause, int existingRowidReg, int rowDone, int[] upsertLabels)
        {
            if (clause.DoNothing)
            {
                _b.AddOp2(Opcode.Goto, 0, rowDone);
                return;
            }

            _b.AddOp2(Opcode.SCopy, existingRowidReg, _existingRowidReg);
            _b.AddOp2(Opcode.Goto, 0, upsertLabels[_ins.Upserts.IndexOf(clause)]);
        }

        private void EmitPrimaryKeyConflict(int rowDone, int[] upsertLabels)
        {
            int noConflict = _b.MakeLabel();
            var replacedRow = _replacedRows?.BeginSite();
            _b.AddOp3(Opcode.NotFound, InsertTableCursor, noConflict, _rowidReg);
            if (RowidUpsert is { } clause)
            {
                EmitUpsertOf(clause, _rowidReg, rowDone, upsertLabels);
            }
            else if (RowidConflict == ConflictClause.Ignore)
            {
                _b.AddOp2(Opcode.Goto, 0, rowDone);
            }
            else if (RowidConflict == ConflictClause.Replace)
            {
                _replacedRows!.EmitDelete(replacedRow!.Value, _rowidReg);
            }
            else
            {
                _b.AddOp4Str(Opcode.Halt, RowidConflictCode(_table), HaltAction(RowidConflict), 0,
                    _table.IsFts5 ? "constraint failed" : $"UNIQUE constraint failed: {_table.Name}.{RowidKeyName}");
            }
            _b.ResolveLabel(noConflict);
        }

        private void EmitUniqueConflict(int indexPosition, int rowDone, int[] upsertLabels)
        {
            IndexInfo index = Indexes[indexPosition];
            if (!index.Unique)
                return;
            UpsertClause? clause = UpsertFor(index);
            ConflictClause action = EffectiveConflict(Mode, index.Conflict);
            bool probesEveryIndex = ChecksRowidLast || (Mode == ConflictClause.None && DeclaresConflicts(_table, Indexes));
            if (clause == null && !probesEveryIndex && action is (ConflictClause.None or ConflictClause.Abort))
                return;

            int keyCount = index.Columns.Count;
            var replacedRow = _replacedRows?.BeginSite();
            int notInIndex = EmitSkipUnlessRowInIndex(index, _baseReg, Context, _table, _ins.Table);
            int keyReg = EmitIndexKeyFromRow(index, _baseReg, _columnCount, _rowidReg, Context, _table, _ins.Table);
            int conflict = _b.MakeLabel();
            int next = _b.MakeLabel();
            int probe = _b.AddOp4Int(Opcode.IdxConflict, InsertIndexCursorBase + indexPosition, conflict, keyReg, keyCount);
            _b.Vdbe.AOp[probe].P5 = VdbeOpFlags.IdxConflictStoresRowid;
            _b.AddOp2(Opcode.Goto, 0, next);
            _b.ResolveLabel(conflict);
            if (clause != null)
            {
                EmitUpsertOf(clause, keyReg + keyCount, rowDone, upsertLabels);
            }
            else if (action == ConflictClause.Ignore)
            {
                _b.AddOp2(Opcode.Goto, 0, rowDone);
            }
            else if (action == ConflictClause.Replace)
            {
                _b.AddOp3(Opcode.NotExists, InsertTableCursor, next, keyReg + keyCount);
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

        private void EmitIndexWrites(Opcode opcode, int baseReg, int rowidReg)
        {
            foreach (int i in ConstraintCheckOrder(Indexes))
                EmitIndexEntryWrite(opcode, InsertIndexCursorBase + i, Indexes[i], baseReg, _columnCount, rowidReg, Context, _table, _ins.Table);
        }

        private void EmitUpsertUpdate(UpsertClause clause, int rowDone)
        {
            _b.AddOp3(Opcode.NotExists, InsertTableCursor, rowDone, _existingRowidReg);
            var excludedCtx = new CompileContext(Context)
            {
                RowBaseReg = _baseReg,
                RowTable = _table,
                RowTableName = "excluded",
                RowRequiresQualifier = true,
            };
            EmitSkipUnlessTrue(clause.Where, excludedCtx, rowDone);

            var update = new UpdateStmt
            {
                Table = _ins.Table,
                Schema = _ins.Schema,
                OnConflict = ConflictClause.Abort,
                Sets = clause.Sets!,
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
