# Statement compilers (DDL, DML, PRAGMA, TCL, triggers, metadata)

**Purpose.** Generate VDBE programs for every non-SELECT statement. DDL
compilers also update the in-memory `DatabaseSchema` and write
`satsavi_master`; DML compilers handle constraints, indexes, foreign keys,
triggers, UPSERT and RETURNING.

**Folder / namespace.** `src/SatsaviDB/Compiler/Statements/`
(`DdlCompiler.cs`, `DmlCompiler.cs`, `DmlCompiler.Insert.cs`,
`DmlCompiler.Update.cs`, `DmlCompiler.Delete.cs`, `PragmaCompiler.cs`,
`TclCompiler.cs`, `TriggerCompiler.cs`, `MetadataCompiler.cs`); plus the
inline ATTACH/DETACH/VACUUM cases in `SqlStatementCompiler`.

**Depends on / used by.** Uses `ExprCompiler`, `CompileContext`,
`StatementSerializer`, `DatabaseSchema`, and many helpers in Planning's
`PhysicalSelectCompiler` (`SetupDmlCtes`, `EmitReturningFromRegs`,
`EmitStrictTypeChecks`, `EmitCheckConstraints`, `CollectWhereTerms`,
`SelectQueryPlan`, `EmitForeignKeyDeleteCheck`, `ReconstructCreateTableSql`,
`ExpandResultColumns`). Called by `SqlStatementCompiler.Compile`.

## Invariants

- Object names are checked before any opcode is emitted, matching SQLite's messages
  (`DdlCompiler.EnsureTableNameAvailable`, `EnsureIndexNameAvailable`): an existing table or view in the
  same schema fails with "table X already exists" / "view X already exists" unless IF NOT EXISTS; a
  name taken by an index fails with "there is already an index named X" even with IF NOT EXISTS; CREATE
  INDEX on a table name fails with "there is already a table named X"; a duplicate index fails with
  "index X already exists" unless IF NOT EXISTS. Table lookup is schema-scoped
  (`DatabaseSchema.FindTableInSchema`); indexes are one namespace. Pinned by `SchemaNameCollisionTests`.
- Write statements start with `Opcode.Transaction` P2=1
  (`CompileCreateTable`, `CompileDropTable`, `CompileCreateIndex`,
  `CompileDropIndex`, `CompileAlterTable`, `CompileInsert`, `ANALYZE`,
  `REINDEX`); schema-changing DDL ends with `EmitSchemaCookieIncrement`
  (`ReadCookie`/`AddImm`/`SetCookie`), which is how other connections notice
  the change.
- Catalog rows are 5 columns `(type, name, tbl_name, rootpage, sql)` in
  `satsavi_master` (or `schema.satsavi_master` for attached DBs); `sql` is
  `Statement.OriginalSql` or a reconstruction.
- DDL mutates `DatabaseSchema` during compilation, not execution
  (`CompileCreateTable` `AddTable`, `CompileCreateIndex` `AddIndex`,
  `CompileDropTable` `RemoveTable`, `CompileDropIndex` `DropIndex`, all of
  `CompileAlterTable` except the DROP COLUMN data rewrite,
  `TriggerCompiler.Compile` `AddTrigger`/`DropTrigger`).
- DML cursor layout: target table cursor 0, index cursors `100 + i`
  (`insIdxBase`), CTE cursors from 200 (`SetupDmlCtes`), view-trigger
  ephemeral cursor 50 (`CompileDelete`/`CompileUpdate`).
- Triggers fire through `Opcode.VCallStmt` whose P4 is
  `table \x01 whenSql \x02 bodySql`, built by `TriggerCompiler.EmitTriggers`
  from `StatementSerializer` output; the executor re-parses and compiles it
  per row.
- TCL: `BEGIN` -> `Transaction` (mode 0/1/2) + `AutoCommit 0`; `COMMIT` ->
  `AutoCommit 1`; `ROLLBACK` -> `AutoCommit 1,1` or `Savepoint 2 name`;
  `SAVEPOINT` -> `Savepoint 0`; `RELEASE` -> `Savepoint 1`.

## Key types

| Type | Role |
|---|---|
| `DdlCompiler` | CREATE/DROP TABLE and VIEW, CTAS, CREATE/DROP INDEX, ALTER TABLE |
| `DmlCompiler` (partial) | INSERT (VALUES, SELECT, DEFAULT VALUES, OR conflict, UPSERT, RETURNING), UPDATE (FROM, ORDER BY/LIMIT, RETURNING), DELETE (ORDER BY/LIMIT, RETURNING, rowid fast path `CanUseRowidDeleteFastPath`), INSTEAD OF triggers on views |
| `PragmaCompiler` | 75 named PRAGMA cases; unknown names return an empty result |
| `TclCompiler` | BEGIN/COMMIT/ROLLBACK/SAVEPOINT/RELEASE |
| `TriggerCompiler` | CREATE/DROP TRIGGER (schema only) and `EmitTriggers` |
| `MetadataCompiler` | ANALYZE (`Opcode.Analyze`), REINDEX, CREATE VIRTUAL TABLE (`Opcode.CreateVirtualTable`), stub `TableInfo` builders for subqueries and table-valued functions |

- INSERT applies a column's DEFAULT only when the column is omitted (not
  named in the column list, or `DEFAULT VALUES`); an explicit NULL is stored
  as NULL (`CompileInsert` `suppliedColumns`, VALUES and SELECT sources).

## Flow (INSERT example)

`CompileInsert`: Init/Transaction, resolve table (view with INSTEAD OF
trigger -> fire triggers per VALUES row and halt), open table and all index
cursors, set up CTEs, then per row evaluate values into registers and run
defaults/generated columns, STRICT and CHECK checks, unique-index conflict
checks (`EmitIdxConflictChecks`) honoring OR IGNORE/REPLACE and upsert,
BEFORE triggers, `Insert`, index inserts (`EmitIdxInserts`), FK checks
(`EmitForeignKeyInsertCheck`), AFTER triggers and RETURNING rows.
Unverified: the exact order of these steps for every branch of
`CompileInsert` (VALUES, SELECT source, rowid fast paths).

## Process-wide state

None static. Everything is per compile (`VdbeBuilder`, `CompileContext`) or
on the connection's `DatabaseSchema`.

## Tests

`tests/SatsaviDB.Tests/Sql/DdlTests.cs`, `DmlTests.cs`,
`InsertRegressionTests.cs`, `ConstraintTests.cs`, `UpsertTriggerTests.cs`,
`PragmaTests.cs`, `AnalyzeCommandTests.cs`, `CommandLifecycleTests.cs`;
transactions in `tests/SatsaviDB.Tests/Concurrency/`; catalog format in
`tests/SatsaviDB.Tests/Durability/`.

## How to change it

- New PRAGMA: add a `case` in `PragmaCompiler.CompilePragma` (name is
  lower-cased), set column count/names with `SetNumCols`/`SetColName`, add
  a test in `PragmaTests.cs` and, if SQLite defines the output, a
  differential check. If the PRAGMA must take effect without running a
  program, see `SatsaviCommand.TryExecutePragmaDirectNonQuery` (API, handles `cache_size`) for the
  pattern.
- New DDL that changes persistent schema: write the catalog row in the
  program, call `EmitSchemaCookieIncrement`, make
  `SatsaviConnection.LoadSchema` understand the row type, and add a
  close/reopen test. Do schema mutation only after all validation, or
  roll it back on error.
- New DML clause: extend the parser, the relevant `DmlCompiler` part,
  `StatementSerializer.InsertToSql`/`UpdateToSql`/`DeleteToSql` (trigger
  bodies use them), and add tests in `DmlTests.cs` plus
  `SqliteSemanticDifferentialTests.cs`.

## Known issues and risks

All "observed" items were reproduced with the built library.

- Failed DDL leaves schema changes behind: `CREATE TABLE s(a FOO) STRICT`
  throws after `AddTable`, and a later `SELECT * FROM s` returns the
  `satsavi_master` rows (RootPage 0 falls back to page 1). Observed.
- Triggers are never persisted: `TriggerCompiler.Compile` emits only `Halt`.
  Observed: a trigger no longer fires after reopen. Duplicate trigger names
  and `DROP TRIGGER` of a missing trigger without IF EXISTS raise no error;
  `CREATE TRIGGER` on a missing table is accepted.
- Views are written to `satsavi_master` with type `view`
  (`CompileCreateTable`), but `SatsaviConnection.LoadSchema` (API) only
  reads `table` and `index` rows. Observed: a view is "no such table"
  after reopen. View SQL is also stored through the lossy serializer
  (parsing.md).
- Trigger bodies are re-serialized with `StatementSerializer.ToSql`, which
  drops `INSERT ... SELECT`. Observed: after
  `CREATE TRIGGER ... BEGIN INSERT INTO logt SELECT NEW.a*10; END`, every
  insert into the table fails with "Parse error: Expected Values but got
  Eof". Statement kinds other than INSERT/UPDATE/DELETE/SELECT in a body
  throw `NotSupportedException` when the triggering statement compiles.
- ALTER TABLE ADD COLUMN, RENAME TO, RENAME COLUMN, ALTER COLUMN, ADD/DROP
  CONSTRAINT change only memory; the catalog `sql` is not rewritten.
  Observed: after reopen the added column and the rename are gone.
  `RENAME COLUMN` of a missing column is silent; `RENAME TO` does not
  update index `TableName`, triggers, or attached-schema keys.
  `DROP CONSTRAINT` only matches CHECKs added by `ADD CONSTRAINT` (table
  constraint names are discarded by the parser).
- CTAS (`CREATE TABLE ... AS SELECT`) is a hand-written nested loop in
  `CompileCreateTable` that ignores JOIN ON, GROUP BY, aggregates, DISTINCT,
  ORDER BY and LIMIT, and throws `NullReferenceException` for a subquery
  FROM (after the table was added). Observed: `AS SELECT count(*) ...`
  inserts one NULL row per source row; `... ORDER BY a LIMIT 1` copies all
  rows.
- `CREATE INDEX` on a missing column silently indexes column 0
  (`colIdx < 0 ? 0 : colIdx`); expression index columns are also stored as
  column 0 (see logical.md for the wrong results this causes).
- Partial indexes are maintained as full indexes on INSERT
  (`EmitIdxInserts`/`EmitIdxConflictChecks` never read `WhereExpr`).
  Observed: two rows with `a = 1` under
  `CREATE UNIQUE INDEX uq ON u(a) WHERE a > 100` raise
  "UNIQUE constraint failed", yet `count(*)` is 2 afterwards.
- `REINDEX` rebuilds keys from `ColumnIndexes` only, ignoring
  `ColumnExprs` and `WhereExpr` (`MetadataCompiler.Compile(ReindexStmt)`).
- INSERT into a missing table succeeds silently: `table == null` makes
  `rootPage = 1`, so the program opens page 1 (the catalog) for write.
  Observed no error; Unverified what is written. Too few VALUES are also
  accepted silently. (Unknown INSERT/UPDATE target columns are rejected by
  `NameResolver`, binding.md.) `INSERT INTO t(rowid, ...)` ignores the
  rowid value: observed rowid 0 with an INTEGER PRIMARY KEY, next rowid
  without one.
- `DELETE ... RETURNING *` returns only the first column (observed).
- `DROP TABLE` never frees the table b-tree (no `Destroy`, unlike
  `CompileDropIndex`) and leaves its indexes in the schema.
- PRAGMA gaps: `foreign_keys` always reports 1 and ignores writes;
  boolean flags treat any string other than `"0"` as on, so
  `PRAGMA recursive_triggers = false` reads back 1 (observed);
  `table_info` always returns NULL `dflt_value` and `pk` as 0/1 instead of
  the key position; `table_xinfo` is identical to `table_info`;
  `temp_store`, `incremental_vacuum`, `data_store_directory` and the
  `analysis_limit`... `wal_hook` group are no-ops.
- `ANALYZE` ignores its target (`MetadataCompiler.Compile(AnalyzeStmt)`
  passes only the schema name). `ATTACH` with a non-literal file name
  attaches `""` (`SqlStatementCompiler.CompileAttach`). `VACUUM` ignores
  schema and INTO.
