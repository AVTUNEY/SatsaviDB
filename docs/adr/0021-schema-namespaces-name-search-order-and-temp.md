# ADR-0021. Schema namespaces, name search order and the TEMP database

Status: accepted (owner approval, PLAN W5.40 and W0.7; implements ADR-0017)
Date: 2026-12-12

## Context
ADR-0017 listed what blocked TEMP: attached schemas loaded only tables, index and trigger names were
global, unqualified names searched main only, `schema.table.column` ignored the schema, `ATTACH
':memory:'` created a file and `PRAGMA database_list` listed main only. ADR-0020 made attached files
transactional. This ADR records how the remaining items were solved and how TEMP is built on them.

## Decision
1. **One `DatabaseSchema`, per-schema keys.** Objects of every database live in the connection's
   `DatabaseSchema`, keyed by `QualifiedKey(schema, name)`. `IndexInfo.Name` is the key (bare name in
   `CatalogName` for non-main indexes) so planner code that passes index names around needs no schema
   argument; `IndexesForTable`/`TriggersOnTable`/`TriggersForTable` take the `TableInfo`. The planner
   was changed only mechanically (that call shape, and schema tags on `OpenRead`).
2. **Routing by object.** Compilers tag every table cursor with `schema.name` and every cookie, destroy
   and clear with the schema (`SchemaRouting`); the executor joins and routes to the owning B-tree.
3. **Search order before binding.** `SchemaQualifier.ResolveSearchOrder` writes the schema of each
   unqualified reference into the AST before `NameResolver` runs: temp, main, then attached databases
   in attach order, like SQLite. CREATE without a schema targets main (temp with TEMP). View and trigger
   bodies are fixed to their own database (SQLite's `sqlite3Fix*`): `SchemaQualifier.Qualify` at creation
   and load. Temp views are bound in search order when created; temp triggers are not fixed.
4. **TEMP is an attached in-memory database named `temp`**, created on first reference (TEMP DDL,
   `temp.` names, `satsavi_temp_master`; `DatabaseSchema.EnsureTempSchema` → `CreateTempDatabase`), with
   its own catalog (`temp.satsavi_master`, alias `satsavi_temp_master`), schema cookie and private
   `MemStore`. It takes part in transactions and savepoints like any attached database (ADR-0020; no
   writer gate, committed last). It is never written to disk and disappears on close. `DETACH temp`
   fails; it is listed as seq 1 in `PRAGMA database_list` once it exists and does not count against
   `MaxAttached`.
5. **Internal SQL names main explicitly** (`main.satsavi_master`, `main.satsavi_stat1`, foreign-key action
   and check queries), so a temp object never shadows the engine's own lookups.

## Consequences
- Differential tests against SQLite: `Sql/AttachedSchemaObjectTests`, `AttachedNameSearchOrderTests`,
  `AttachDatabaseListTests`, `TempSchemaTests` (shadowing, triggers in both directions, views, rollback,
  savepoints, reopen, second connection).
- A write to a temp table still runs under the main writer gate and a (possibly empty) main write
  transaction; SQLite takes no main lock for it. Concurrency only, no semantic difference.
- Not supported in temp or attached databases: integrity check (main only). Virtual tables,
  AUTOINCREMENT and ANALYZE statistics were added by PLAN W6.10. `PRAGMA schema.x` for settings such as `journal_mode` applies to main.
- A subquery whose FROM item shadows an outer alias still resolves `alias.col` to the outer table
  (planner scoping, independent of schemas).
