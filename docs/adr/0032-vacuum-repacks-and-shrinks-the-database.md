# ADR-0032. `VACUUM` repacks every tree and commits a smaller database

Status: accepted (owner approval 2026-12-13; no file-format change)
Date: 2026-12-13

## Context
`VACUUM` ran without an error and freed nothing (G19): it committed an empty transaction. Deleted rows leave
pages on the free list and leave other pages partly filled, because `BtCursorExt.Delete` never merges pages. No code
path could make a file smaller. The pager only let `_dbSize` grow, the rollback commit never truncated the database
file, and a checkpoint neither skipped frames past the committed size nor truncated the file.

## Options
1. Move pages from the end into free pages and fix the pointers. Cheap, but half-empty pages stay half empty, so
   deleting every other row frees nothing. SQLite frees that space.
2. Build a new file and rename it over the old one. Other connections and processes keep the old file open; a WAL,
   a hot journal or a reader would belong to the wrong file.
3. Build the packed pages and write them over the old pages in one ordinary transaction, as SQLite does.

## Decision
Option 3.

- `BTree.Compact` (`BTree.Compaction.cs`) reads the catalog, copies the leaf cells of every listed tree in key order
  into full pages and builds new interior levels. Cells are copied as bytes, so no value, key or rowid is decoded
  or compared. Catalog rows get the new root pages, the free list becomes empty.
- Reading is checked: each page may be visited once, flags must agree within a tree, rowids must ascend and cells
  must lie inside their page. Anything else returns `Corrupt` before a page is written.
- The statement is one transaction: index-order upgrade if pending (ADR-0023), compaction, schema cookie + 1. The
  cookie makes other connections reload the schema, because root pages moved.
- `Pager.ShrinkImage` is the only way to a smaller database. Every other commit writes at least the size that was
  committed before, so an outdated size in one connection can never cut off pages.
- Rollback modes: the pages that will be cut off are journaled first; the commit writes the pages, truncates the
  file, syncs it and then finalises the journal. A crash before that replays the journal, which restores the pages
  past the new end.
- WAL: the commit frame carries the smaller size. A checkpoint skips frames past the committed size. It truncates and
  syncs the database file only when it resets the WAL: no reader is registered then, and the WAL still holds the whole
  commit if the process dies before the reset.
- `VACUUM INTO` writes the same packed pages to a new file from a read transaction. It no longer needs the exclusive
  lock, so it runs beside readers and also saves `:memory:` databases.

The page, WAL, journal and index formats are unchanged. Older builds can open the result.

## Consequences
- In WAL mode the file shrinks at the next checkpoint that resets the WAL, not at the commit (as in SQLite).
- The packed database is built in memory, and its changed pages stay in the page cache until the commit. `VACUUM`
  needs about the size of the packed database in memory, twice for a moment. A WAL commit above 2 GB of pages fails
  with `TooBig` and changes nothing.
- The rollback journal grows to the size of the old database, the WAL to the size of the packed one.
- Evidence: `VacuumCompactionTests`, `VacuumCrashRecoveryTests` (every crash point in DELETE, TRUNCATE, PERSIST and WAL
  mode), `VacuumIoFaultTests`, and random sessions with `VACUUM` compared with SQLite.
