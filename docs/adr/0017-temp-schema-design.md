# ADR-0017. TEMP schema: design and blocking issues

Status: accepted (implemented; see Outcome)
Date: 2026-12-12

## Context
PLAN W0.7. `CREATE TEMP ...` and every `temp.`-qualified DDL fail with "temporary ... are not supported"
(`DdlCompiler.RejectTemp`, `TempSchemaTests`). SQLite gives each connection a private `temp` database:
objects in it are invisible to other connections, never persisted, reachable as `temp.x`, and shadow
`main` and attached objects of the same name in unqualified lookups; its catalog is `sqlite_temp_master`.
The natural implementation reuses ATTACH: a per-connection in-memory B-tree attached as schema `temp`.
The ATTACH path was examined first (probe and `AttachedSchemaNameResolutionTests`).

Fixed in this change (safe, with tests):
- `DatabaseSchema.FindTable(name, schema)` returned the main table whenever one with that bare name
  existed, so `aux.x` and `temp.x` resolved to `main.x`. `INSERT/UPDATE/DELETE aux.x` then wrote into
  `main.x` of the main file, and `SELECT * FROM temp.x` read the main table. It now looks only in the
  named schema; an unknown schema gives "no such table".
- `CreateBtree` with an `aux.x` tag set the new root page on `main.x` instead of `aux.x`.

## Blocking issues (unfixed; each is a prerequisite for TEMP)
1. **Writes to an attached database are never committed.** `ExecuteCreateBtree` and DML open write
   cursors on the attached `BTree` (after `BeginTrans(1)`), but autocommit and `COMMIT` commit only the
   main B-tree; closing the connection rolls the attached transaction back. Data written through
   `aux.` disappears on close. There is no multi-database commit (SQLite: super-journal), so even a
   committed write would not be atomic with the main file. TEMP needs at least "commit temp after main
   succeeds, roll it back with main" including savepoints.
2. **Attached schemas are loaded partially.** `SatsaviConnection.AttachDatabase` copies only tables;
   indexes, triggers and views of the attached file are not loaded, so DML on an attached table does
   not maintain its indexes.
3. **Index and trigger names are global.** `_indexes`, `_triggers` and `IndexesForTable` are keyed by
   bare name, so a temp index or trigger would collide with a main one. `RemoveTable(name, schema)`
   ignores `schema`: `DROP TABLE aux.x` removes `main.x` from the in-memory schema.
4. **Unqualified lookup searches main only.** SQLite searches temp, then main, then attached databases
   in attach order. All callers pass `SchemaName ?? "main"` to `FindTable`; shadowing needs one
   resolver used by binder, planner and DML compilers (other modules' code).
5. **Column binding ignores the schema.** `aux.x.v` and `main.x.v` bind to the same source when both
   tables are named `x` (`SELECT count(*) FROM aux.x JOIN main.x ON aux.x.v <> main.x.v` returns 0,
   SQLite 1).
6. **`ATTACH ':memory:'` creates a file.** `AttachDatabase` opens connection string `""`, which
   `ParseDataSource` maps to `database.satsavi` in the working directory.
7. **`PRAGMA database_list`** lists only `main`.

## Proposed design (once 1-5 are fixed)
- Storage: a private `MemoryVfs` B-tree per connection (`OpenFlags.Memory`, never `DatabaseEnvironment`,
  no writer gate), created on the first temp DDL and closed with the connection. Database index 1,
  schema name `temp`, catalog `satsavi_temp_master` (`SchemaTableNames.TempMaster`) with the same row
  format as `satsavi_master`, its own schema cookie; queried as `sqlite_temp_master`-equivalent.
- Schema: `TableInfo.Schema = "temp"`, keys `temp.<name>`; indexes and triggers keyed by
  `(schema, name)`. `ResetMainSchema` already keeps non-main objects, so another connection's DDL
  reload does not drop temp objects. Temp triggers may target main tables (SQLite allows it).
- Resolution: one `ResolveTable(name, schema?)` with order temp, main, attached; `CREATE TEMP` and
  `temp.` route DDL to index 1; `EnsureTableNameAvailable` checks only the target schema, so a temp
  table may shadow a main table (W0.1 rejects that today only because temp is rejected).
- Transactions: the `Transaction` opcode begins the temp B-tree when a program touches it; COMMIT
  commits main first, then temp (temp cannot fail durably); ROLLBACK and failed commits roll back both;
  savepoints are mirrored. Temp writes need no writer gate and no WAL.
- Caches: plan cache entries depend on the temp schema version as well (`PlanGeneration`).
- Tests: differential tests against SQLite for creation, shadowing, `temp.` qualification, triggers,
  rollback, savepoints; reopen tests proving nothing persists; two-connection tests proving isolation.

## Consequences
TEMP stays rejected explicitly (W0.7 remains partial). The two name-resolution fixes stop writes to
`aux.x` from landing in the main file. Items 1-7 are recorded for the owners of the binder, planner and
DML compilers; item 1 changes transaction semantics and needs its own ADR.

## Outcome (2026-12-12)
Items 1-7 are fixed: item 1 by [ADR-0020](0020-attached-database-transactions-and-super-journal.md)
(attached B-trees join BEGIN/COMMIT/ROLLBACK/savepoints; super-journal for multi-file commits), items
2-7 and TEMP by [ADR-0021](0021-schema-namespaces-name-search-order-and-temp.md). TEMP follows the
proposed design with these differences: the temp catalog is page 1 of the temp B-tree, reachable as
`temp.satsavi_master` and `satsavi_temp_master`; temp writes still take the main writer gate; temp
virtual tables are rejected. The explicit TEMP rejection (`DdlCompiler.RejectTemp`) was removed once
`TempSchemaTests` (differential against SQLite) passed.
