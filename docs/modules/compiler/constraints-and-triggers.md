# Constraints, upserts, RETURNING and triggers

**Purpose.** The rules that decide what happens when a changed row meets a constraint, which rows `RETURNING`
gives back, and how trigger programs see the row. The row bodies are in [insert.md](insert.md) and
[update.md](update.md).

## Definition checks

`DefinitionRules` runs only for new statements, never while a stored schema is loaded, so files written before a
check existed still open.

- `CheckName`: names that start with `sqlite_` are reserved.
- `CheckTable`: one PRIMARY KEY, a key for WITHOUT ROWID tables, at least one column that is not generated, no
  DEFAULT or key on a generated column, no loops between generated columns, known foreign-key columns.
- `CheckIndex` and generated columns: no subqueries, parameters, aggregates, window functions or functions whose
  result changes from call to call (`VolatileFunctions`). CHECK constraints allow the last group, as SQLite does.
- `CheckTrigger`: no parameters in the body and no schema name on the changed table.
- `ALTER TABLE ... ADD COLUMN` (`DdlCompiler.PlanAddColumn`) applies the same rules and reads the stored rows when
  the column has a CHECK or is generated and NOT NULL (`DmlCompiler.EmitConstraintCheckOfStoredRows`). A default
  that has to be computed is refused when the table has rows.

## Loading tables

`SatsaviConnection.TryParseSimpleCreateTable` reads plain column lists without the parser. A word that starts a
constraint (`ConstraintKeywords`) is never a name or a type there; such tables go to the parser. Without that rule
`c UNIQUE` became a column of the type `UNIQUE` after a reopen and lost its index.

## Conflict clauses

- A constraint keeps its own clause: `ColumnInfo.NotNullConflict`, `TableInfo.RowidConflict`, `IndexInfo.Conflict`.
  The clause of the statement wins when there is one (`DmlCompiler.EffectiveConflict`). CHECK has no own clause.
- Two equal key constraints share one index; different clauses on them are an error.
- Order of the checks (`ConstraintCheckOrder`), which decides the reported constraint and the surviving row: the
  rowid, then the indexes from the newest to the oldest, with indexes declared `ON CONFLICT REPLACE` at the end. A
  rowid declared `ON CONFLICT REPLACE` is checked last (`ChecksRowidAfterIndexes`). Index entries are written in
  the same order.
- Automatic indexes are created in the order of their declarations (`SchemaObjectFactory.CreateAutoIndexes`).
- Unique indexes are probed before the write when any clause needs it; otherwise `IdxInsert` reports the conflict.

## Upserts

`InsertStmt.Upserts` holds the clauses in order. Only the last one may have no target. A target term is an
expression: a column name matches the index column with any collation, `a COLLATE x` only that collation, and other
expressions have to be the index expression (`UpsertTargetIsIndexColumn`). `EmitKeyConflicts` checks the targeted
keys first, in clause order, then the remaining ones. DO UPDATE always runs with ABORT.

## RETURNING

`ReturnedRows` stores the rows in ephemeral cursor 96 and emits them after the last change and the foreign-key
check of the statement (`ForeignKeyTiming.EndOfStatement`). A caller that reads one row and closes the reader has
therefore changed every row and run every trigger. Values are taken before the AFTER triggers run; subqueries are
evaluated again for each row (`VdbeExecutor.SubqueryResultChanges`). Only the changed table is visible, under its
own name. Views with INSTEAD OF triggers return the row the trigger received.

## Triggers

- Without BEFORE, AFTER or INSTEAD OF a trigger runs before the change.
- Triggers of the same event run from the newest to the oldest (`DatabaseSchema.TriggersForTable`).
- `new.rowid` and `old.rowid` work in tables without an INTEGER PRIMARY KEY: `TriggerCompiler.EmitTriggers` passes
  one value more than the table has columns, and `ExprCompiler.TriggerRowPosition` finds it. `new.rowid` is -1 in a
  BEFORE INSERT trigger when the statement does not supply one.
- The message of `RAISE` may be an expression; `Halt` takes it from register P3.

## Tests

`DeclaredConflictDifferentialTests`, `TableDefinitionDifferentialTests`, `ChangeStatementDifferentialTests`,
`ReturningCompletionTests` (all in `tests/SatsaviDB.Tests/Sql/`) and
`Durability/SchemaPersistenceTests.Table_KeepsItsTypesAndUniqueRulesAfterReopen`.

## Known differences

- WITHOUT ROWID tables are stored and scanned by a hidden rowid, so a multi-row UPDATE visits rows in insertion
  order (SQLite: key order). An `INTEGER PRIMARY KEY` there refuses values that are not integers.
- Triggers started by foreign-key actions do not inherit the conflict clause of the statement.
