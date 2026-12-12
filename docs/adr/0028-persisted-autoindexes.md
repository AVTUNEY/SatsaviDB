# ADR-0028. Autoindexes for UNIQUE and PRIMARY KEY stay in memory until a format gate exists

Status: proposed (needs owner approval of a schema format bump)
Date: 2026-12-12

## Context

SQLite stores one index per UNIQUE constraint and per PRIMARY KEY that is not the rowid: a b-tree plus a
catalog row `('index', 'sqlite_autoindex_<table>_<N>', <table>, <rootpage>, NULL)`, numbered from 1 in the
order the constraints appear. `PRAGMA index_list` reports them with origin `u` or `pk`.

This engine builds them as in-memory `IndexInfo`s (`SchemaObjectFactory.CreateAutoIndexes`: `IsAutoIndex`,
`RootPage = 0`, named `satsavi_autoindex_<table>_<columns>`). `SatsaviConnection.LoadSchema` recreates them
from the table definition and fills them with a table scan on every open and every cross-connection schema
reload; `PRAGMA index_list` reports origin `c` (`PragmaCompiler`). There is no catalog row (PLAN W5.54).

Persisting them is more than writing a catalog row:

- Every build reads the catalog with `SatsaviConnection.ReadCatalogRows`, which skips a row whose `sql` is
  NULL. An older build opening a file with persisted autoindex rows would ignore them, keep its in-memory
  autoindexes and write rows without maintaining the persisted b-trees. A newer build opening the file
  afterwards would trust stale b-trees: missed UNIQUE violations and wrong index scans, a data-integrity
  failure without an error.
- It therefore needs a schema format bump (ADR-0016 mechanism: raise the header schema format when the first
  such row is written, so older builds refuse the file). ADR-0023 already proposes format 6 for collated
  index keys; the two must be ordered or combined.
- CREATE TABLE, ALTER TABLE (DROP COLUMN, RENAME), DROP TABLE, VACUUM,
  REINDEX, integrity check and the attached/TEMP databases would all have to create, rename, destroy and
  check the new b-trees, and existing files need a migration (build the b-trees on the first write after
  open, inside the transaction that raises the format).

## Decision

Not now. Autoindexes stay in memory and are rebuilt on open; no catalog rows are written and nothing in the
file changes. The persisted design, when the owner approves a format bump, is:

1. A new schema format (after ADR-0023's, or shared with it) raised by the transaction that writes the first
   autoindex row.
2. Names `satsavi_autoindex_<table>_<N>`, `N` from 1 in constraint order (PRIMARY KEY or UNIQUE column
   constraints in column order, then table constraints); a UNIQUE constraint folded into the key index uses
   no number. Rows `('index', name, table, rootpage, NULL)`.
3. Index maintenance through the persistent index path (`PersistentIndexStore`) like any CREATE INDEX b-tree;
   `PRAGMA index_list` origin `u`/`pk`.
4. Files below the new format keep in-memory autoindexes until their first write transaction, which builds
   the b-trees and rows and raises the format atomically.

## Consequences

- Remaining SQLite differences, unchanged by this ADR: no `satsavi_autoindex_*` catalog rows, autoindex
  names and `index_list` origin differ, and opening a file rescans every table with UNIQUE or a non-alias
  PRIMARY KEY (schema.md, known issues).
- No file format, catalog or index change is made, so old files and older builds are unaffected and the
  work does not collide with ADR-0023's index key encoding.
