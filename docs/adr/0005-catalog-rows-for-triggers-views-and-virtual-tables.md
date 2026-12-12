# ADR-0005. Catalog rows for triggers, views, ALTER TABLE and FTS tables

Status: accepted
Date: 2026-12-12

## Context
Before this change `satsavi_master` held only `table` and `index` rows that the engine read back
(PLAN W0.2). Triggers were never written, views were written with type `view` and an allocated but unused
root page and ignored on load, ALTER TABLE changed only memory, FTS5 tables and their rows lived only in
the creating connection, and UNIQUE column/table constraints were dropped on reopen because their
in-memory autoindexes were not rebuilt. All of these silently changed behaviour after close/reopen or in
a second connection. SQLite stores every schema object as a catalog row `(type, name, tbl_name,
rootpage, sql)` and rewrites the `sql` text on ALTER TABLE; SatsaviDB follows its dialect.

## Decision
Within file format v1 / schema format 4 (no header change):

- `trigger` rows: `('trigger', name, target, 0, 'CREATE TRIGGER ...')`, written by CREATE TRIGGER and
  deleted by DROP TRIGGER and by DROP TABLE/VIEW of the target.
- `view` rows keep their type; new views get rootpage 0 and no b-tree. The loader ignores the root page
  of view rows, so views written by older builds load too.
- FTS5 tables: `('table', name, name, 0, 'CREATE VIRTUAL TABLE ...')` plus a regular shadow table
  `<name>_content(id INTEGER PRIMARY KEY, c0, ..., cN)` whose rows are the exact records inserted into
  the FTS table. The in-memory index is a cache rebuilt from that table. fts5vocab tables get only
  their own row. R-tree tables stay memory-only and get no row (superseded by ADR-0030).
- ALTER TABLE rewrites the stored `sql` text in place (same rowid, same rootpage) for the table and every
  index, trigger, view and REFERENCES clause it changes, using SQLite's text-edit rules
  (`SchemaSqlRewriter`).
- UNIQUE autoindexes are not stored. They are recreated from the table definition on load.
- Stored `sql` has trailing semicolons removed, as in SQLite.

## Consequences
- Every DDL kind survives reopen and is visible to other connections (`SchemaPersistenceTests`).
- Files without triggers, FTS tables or ALTERed tables contain exactly the rows older builds wrote.
  Files written by older builds open unchanged (`FileFormatCompatibilityTests`, v1.0 fixture).
- Older builds reading a newer file: trigger rows are ignored (triggers silently do not fire), view
  rows are ignored as before, ALTERed tables load from the rewritten text, and a virtual-table row
  (rootpage 0) makes the open fail with `Corrupt`. A schema-format bump would make every older build
  refuse such files; it was not done because it changes the header and needs a separate decision
  before the first release (PLAN W3).
- Opening a database rescans tables with UNIQUE constraints to rebuild autoindexes. Persisting
  autoindex b-trees would remove that cost but is a format change.
