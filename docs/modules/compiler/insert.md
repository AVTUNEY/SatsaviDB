# INSERT compilation

**Purpose.** How `INSERT` (VALUES, SELECT, DEFAULT VALUES, conflict clauses, UPSERT, RETURNING) becomes a
VDBE program with SQLite's row semantics.
**Folder / namespace.** `src/SatsaviDB/Compiler/Statements/DmlCompiler.Insert.cs` (`CompileInsert`, target and
value-count checks), `DmlCompiler.InsertRow.cs` (`InsertCompilation`, the per-row body),
`DmlCompiler.Constraints.cs` (NOT NULL, CHECK, STRICT, foreign keys).
**Depends on / used by.** `ExprCompiler`, `TriggerCompiler.EmitTriggers`, `PhysicalSelectCompiler.EmitReturningFromRegs`,
`StatementSerializer.SelectWithCtesToSql`, `SqlStatementCompiler` (probe compile of the SELECT source).

## Invariants

- Compile-time errors, before any opcode runs, with SQLite's messages: missing table (`no such table: [schema.]t`),
  view without an INSTEAD OF INSERT trigger (`cannot modify v because it is a view`), unknown target column
  (`table t has no column named x`), generated target column, VALUES rows of different length
  (`all VALUES must have the same number of terms`), and a value count that does not match the targets
  (`table t has N columns but M values were supplied` without a column list, `M values for N columns` with one).
  An FTS5 table's first column is its hidden table-named column; it is never a default target, so positional
  VALUES fill the declared columns (they used to shift by one).
- Targets (`ResolveInsertTargets`): the column list, or every non-generated column. `rowid`, `oid` and `_rowid_`
  that do not name a real column target the rowid itself (`ExplicitRowidTarget`).
- Every source runs the same per-row body (`InsertCompilation.EmitRow`): VALUES rows inline; `INSERT ... SELECT`
  materializes the whole SELECT first (statement CTEs prepended, `SubQueryEval` into ephemeral cursor 90, so
  aggregates, DISTINCT, ORDER BY/LIMIT, FROM subqueries, recursive CTEs and a SELECT that reads the target table
  behave as the SELECT does on its own) and loops over the rows. Parameters inside the SELECT are copied into
  the nested statement (see `docs/modules/execution/opcodes.md`).
- Row order: load values; DEFAULT for every column that is not a target (an explicit NULL stays NULL);
  column affinity; STRICT checks; BEFORE triggers; rowid; every generated column (after the rowid, so an expression over the
  INTEGER PRIMARY KEY sees the new key); NOT NULL and CHECK; foreign-key insert check; rowid conflict;
  unique-index conflicts; `Insert`; index inserts; RETURNING (stored, see
  [constraints-and-triggers.md](constraints-and-triggers.md), also for the order of the checks); AFTER triggers.
- Column affinity (`ExprCompiler.EmitStorageAffinity`, `Opcode.Affinity` with P3 = 1) converts every value
  before constraints, triggers, the record and the index keys see it, with SQLite's rules
  (`VdbeMem.ApplyStorageAffinity`): TEXT stringifies numbers, NUMERIC/INTEGER turn well-formed numeric text
  into INTEGER (or REAL when not integral or out of range) and integral REALs into INTEGER, REAL stores every
  number as REAL, BLOB (no declared type) keeps the value. STRICT tables convert the same way (`ANY` keeps the
  value) and then `TypeCheck` rejects what is still the wrong type with SQLite's message
  (`cannot store TEXT value in INT column t.c`). UPSERT DO UPDATE, every UPDATE body, the single-column
  `PatchRecord` UPDATE (`EmitColumnStorageAffinity`) and CREATE TABLE AS SELECT apply it too. Rows already
  stored are never rewritten.
- Index entries are written and probed only through `EmitIndexEntryWrite`, `EmitIndexKeyFromRow` and
  `EmitSkipUnlessRowInIndex` (statements.md), so partial and expression indexes behave the same on every source.
- Rowid: the explicit rowid target, else the INTEGER PRIMARY KEY column (`SchemaObjectFactory.RowidAliasColumn`,
  rule per table in schema.md and ADR-0022), else `NewRowid`. A NULL source
  allocates `NewRowid` (so NULL or an omitted key gets the next rowid per row, also in multi-row VALUES and
  INSERT ... SELECT); a non-NULL source must pass `MustBeInt` or the statement halts with `datatype mismatch`
  (SQLITE_MISMATCH). The final rowid is copied back into the key column so the record stores the integer. A
  non-integer PRIMARY KEY (for example `TEXT PRIMARY KEY`) gets a new rowid and is enforced by its autoindex
  (schema.md). WITHOUT ROWID tables follow the same rule; they used to copy the key into the rowid, so distinct
  text or composite keys overwrote each other.
- AUTOINCREMENT (ADR-0019, `AutoincrementSequence`): when the table's database has `satsavi_sequence`, the
  statement loads the
  table's `seq` into registers (cursor 95), every `NewRowid` is raised to at least `seq + 1` (when `seq` is already 2^63-1 the row fails with
  `SQLITE_FULL` "database or disk is full", `EmitSequenceExhaustedCheck`, as SQLite does), every stored rowid
  raises `seq`, and `EmitSequenceStore` writes the row back before `Halt`. The row is found by the table's
  catalog name under ASCII case folding, the largest `seq` winning (`AutoincrementSequence.EmitLoad`, schema.md).
- Conflicts on the rowid (only when it came from a value) and on unique indexes: UPSERT targets covered by
  `ON CONFLICT(...)` (all constraints when no target) go to DO NOTHING or the DO UPDATE block; otherwise
  `OR IGNORE` skips the row, `OR REPLACE` deletes the conflicting row (index entries first, not counted as a
  change: `VdbeOpFlags.DeleteWithoutChangeCount`) and goes on,
  `OR FAIL` / `OR ROLLBACK` halt with `ConstraintAction.Fail` / `Rollback` in Halt P2, and ABORT (default)
  halts on a rowid conflict or lets `IdxInsert` raise the unique failure (the statement is then rolled back,
  `docs/modules/execution/statement-atomicity.md`). Unique indexes are probed before the write only when a
  mode needs it (`IdxConflict` with `VdbeOpFlags.IdxConflictStoresRowid` returns the conflicting rowid).
- NOT NULL under `OR IGNORE` skips the row, under `OR REPLACE` stores the column DEFAULT when there is one.
  CHECK under `OR IGNORE` skips the row.
- DO UPDATE (`EmitUpsertUpdate`) positions on the conflicting row, evaluates DO UPDATE WHERE and every SET
  expression against it, where `excluded.x` reads the proposed row (`CompileContext.RowRequiresQualifier`), and
  then runs the ordinary UPDATE row body (`UpdateRowCompilation`, update.md) with conflict mode ABORT, as SQLite
  does. `SharedRowCursors` points that body at the INSERT's table and index cursors. NOT NULL, CHECK, STRICT
  types, UPDATE triggers, foreign keys, generated columns and rowid moves therefore behave exactly like UPDATE.
  The write does not change `last_insert_rowid()`. Never give upsert its own row-write code again: the previous
  copy skipped constraints and triggers.
- The ON CONFLICT target must be the rowid key or a unique index on the same columns (`CheckUpsertTarget`); a partial
  index matches only when the target's WHERE is the index's WHERE. The target WHERE is never a run-time filter.
- BEFORE INSERT triggers (`EmitBeforeTriggers`) run before the rowid is allocated and before any constraint or
  conflict check, so they fire for rows that are then ignored or turned into an update, and they may insert into
  the same table. They read a copy of the row in which a NULL rowid alias is -1.

## Known issues and risks

- A table made AUTOINCREMENT by an older build in a file without `satsavi_sequence` keeps `max(rowid) + 1`
  allocation (ADR-0019).
- Partial unique indexes are probed and maintained as full indexes.
- Tables created by older builds keep their rule, so an old `INT PRIMARY KEY` table stays a rowid alias (ADR-0022).
  Older builds' UPDATE kept the old rowid when the key changed; update.md covers such records.
- A non-alias `INT PRIMARY KEY` does not apply integer affinity on INSERT (`'10'` stays text), so `'10'` and `10`
  do not collide in its unique key (column affinity on INSERT is PLAN W5.44).

## Tests

`tests/SatsaviDB.Tests/Sql/InsertSemanticsDifferentialTests.cs`, `ColumnAffinityDifferentialTests.cs`, `AutoincrementDifferentialTests.cs`, `ColumnDefaultDifferentialTests.cs`,
`UpsertTriggerTests.cs`, `UpsertUpdateSemanticsDifferentialTests.cs`, `InsteadOfTriggerDifferentialTests.cs`, `InsertRegressionTests.cs`, `StatementAtomicityDifferentialTests.cs`.
