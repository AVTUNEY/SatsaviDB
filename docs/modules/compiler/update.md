# UPDATE compilation

**Purpose.** How `UPDATE` on a rowid table (conflict clauses, rowid changes, FROM, ORDER BY/LIMIT, RETURNING)
becomes a VDBE program with SQLite's row semantics.
**Folder / namespace.** `src/SatsaviDB/Compiler/Statements/DmlCompiler.Update.cs` (`CompileUpdate`: views, virtual
tables, the scan loops and the two fast paths), `DmlCompiler.UpdateRow.cs` (`UpdateRowCompilation`, the per-row body).
**Depends on / used by.** `ExprCompiler`, `TriggerCompiler.EmitTriggers`, `ForeignKeyEmitter`,
`EmitIndexEntryWrite`/`EmitIndexKeyFromRow` (statements.md), `PhysicalSelectCompiler.EmitReturningFromRegs`.

## Invariants

- SET targets resolve at compile time (`UpdateRowCompilation.ResolveSetColumn`): a real column wins; otherwise
  `rowid`, `oid` and `_rowid_` target the rowid itself on rowid tables; anything else fails with
  `no such column: X`. Before this, an unknown target or a rowid name wrote the value into the column whose index
  equalled the position of the assignment (data corruption).
- The rowid changes when the statement assigns a rowid name or the rowid alias column
  (`SchemaObjectFactory.RowidAliasColumn`); the last such assignment wins. The new value must pass `MustBeInt`
  (`'7'` and `8.0` are accepted), otherwise the statement halts with `datatype mismatch` (SQLITE_MISMATCH), NULL
  included, as SQLite does. The alias column of the new row is set to the new rowid.
- Row body order (`UpdateRowCompilation.EmitRow`), following SQLite's `sqlite3Update`: read OLD (the alias
  column is taken from the rowid, never from the record); evaluate SET; build NEW; new rowid; generated
  columns (VIRTUAL ones are also computed for OLD and for REPLACE victims); BEFORE triggers (then re-seek the old rowid and skip the row if a trigger deleted it); NOT NULL and
  CHECK; STRICT type checks; rowid conflict; unique-index conflicts; foreign-key RESTRICT checks; re-seek; delete
  the old index entries; write the row; insert the new index entries; foreign-key child checks, actions and NO
  ACTION checks; RETURNING (with the new rowid, stored until the end); AFTER triggers.
- Moving a row: when the rowid changes, every index is maintained (each entry holds the rowid), the old row is
  deleted and the record is inserted at the new rowid; when the new rowid equals the old one the record is
  rewritten in place. Foreign-key checks and actions treat a rowid change as a change of the alias column.
- Conflict clause (`UpdateStmt.OnConflict`). Rowid conflict (new rowid differs and exists): ABORT/FAIL/ROLLBACK
  halt with `UNIQUE constraint failed: t.<alias>` (1555) or `t.rowid` (2579); IGNORE skips the row; REPLACE
  deletes the existing row (index entries first). Unique indexes are probed with `IdxConflict` only for
  IGNORE/REPLACE/FAIL/ROLLBACK; an entry that belongs to the row being updated is not a conflict. ABORT relies on
  `IdxInsert` raising the failure. NOT NULL under IGNORE skips the row, under REPLACE stores the column DEFAULT;
  CHECK under IGNORE skips the row.
- BEFORE triggers may change the row: after re-seeking it, `EmitReloadOfUnassignedColumns` reloads every column the
  statement does not assign, and index deletes read the row as it is stored now (`EmitCurrentRowForIndexDeletes`), not
  OLD. Deleting index entries by OLD values after a nested write corrupts the index.
- Rows removed by REPLACE (INSERT and UPDATE) go through `ReplacedRowEmitter`: foreign-key RESTRICT checks, actions and
  NO ACTION checks as for DELETE, and DELETE triggers when `recursive_triggers` is on.
- Two-pass execution (`UpdateRowCompilation.NeedsTwoPass`): a statement that moves rows, REPLACE that can delete
  other rows, a WHERE that contains a subquery (it may read the table being changed), or a table with UPDATE triggers or foreign keys (nested statements may change the scanned table), first collects the target rowids (`RowidListAdd`; the WHERE is evaluated in that pass) and then
  updates each one after `SeekRowid`, skipping rowids that no longer exist. A moved row is therefore never visited
  twice, and the scan cursor is never stepped after a delete. `UPDATE ... FROM` collects `(rowid, SET values)` per
  target row in sorter 201 instead, because the SET values depend on the FROM row. Index scans collect first also
  when the scan index is maintained. As in SQLite, `UPDATE t SET id = id + 1` over consecutive keys fails on the
  first collision and the statement is rolled back.
- Index scans (UPDATE and DELETE) are opened by `EmitIndexScanStart` (`DmlCompiler.IndexScan.cs`), and the whole WHERE is
  evaluated for every row the scan returns. Relying on the index to enforce part of it changed rows that did not match.
- `UPDATE ... FROM` changes each target row at most once, like SQLite. The target table is the outer loop; every
  join row that passes WHERE evaluates the SET values and deep-copies them (`Opcode.Copy`) into held registers
  (`EmitHeldFromMatch`), so the last matching join row wins. After the FROM loops the row is updated (or collected
  for the two-pass drain) once, if any join row matched; LIMIT counts target rows.
- Change counting: each updated row counts once. The `Delete` of a moved row's old image and of a row removed by
  REPLACE carries `VdbeOpFlags.DeleteWithoutChangeCount` (INSERT OR REPLACE uses it too, so it reports 1 change
  like SQLite instead of 2). UPDATE writes carry `VdbeOpFlags.InsertKeepsLastRowid`, so `last_insert_rowid()` is
  not changed by an UPDATE.
- Fast paths: the single-column record patch (`CanUseSingleColumnRecordPatch`) and the rowid-equality fast path
  (`CanUseRowidUpdateFastPath`) are used only when no constraint, index, trigger, FK, stored generated column or
  rowid change is involved, so they cannot change the outcome.
- `oid`, `_rowid_` and `rowid` inside UPDATE/DELETE/trigger expressions read the rowid of the named (or first)
  table when no real column has that name (`CompileContext.TryResolveRowidName`); they used to read column 0.

## Legacy records whose alias value differs from the rowid

Builds before this change wrote the new key into the record but kept the old rowid (`UPDATE t SET id = 10`), and
`SET rowid = x` overwrote an ordinary column. For the alias column the **rowid is authoritative**: it is the
b-tree key, every index entry carries it, and `WHERE id = ?` seeks by it. Reads through the expression compiler,
UPDATE (OLD values) and DELETE use the rowid. `PRAGMA integrity_check` reports each such row as
`rowid R of table T: INTEGER PRIMARY KEY column C stores V` (NULL counts as consistent; main-database tables
only, `SatsaviConnection.AppendRowidAliasIntegrityErrors`), so `VerifyIntegrityOnOpen` refuses such a file. Nothing is
repaired automatically; `UPDATE t SET <alias> = rowid` rewrites the affected records with the rowid. A column
overwritten by the old `SET rowid` bug cannot be recovered.

Fast paths that read raw record columns never take the alias column: the `Opcode.TableAgg` builders
(`PhysicalSelectCompiler.FastPathCompilation`, `AggregatePlanner`, the filtered count in
`FilteredAggregateEmitter`) decline an INTEGER PRIMARY KEY argument or filter, and the rowid-streaming GROUP BY
(`EmitStreamingGroupByAggregate`) compiles the key through `ExprCompiler` (a `Rowid` read). They used to return
the stale record value for legacy rows (`Sql/RowidAliasFastPathTests.cs`).

## Known issues and risks

- `UPDATE ... ORDER BY`/`FROM` on a view is not applied; INSTEAD OF triggers see every matching view row.

## Tests

`tests/SatsaviDB.Tests/Sql/UpdateRowidDifferentialTests.cs` (moves, conflicts, triggers, FKs, FROM, change
counts, reopen, legacy records), `UpdateDeleteSemanticsTests.cs`, `StatementAtomicityDifferentialTests.cs`.
