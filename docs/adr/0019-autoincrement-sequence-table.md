# ADR-0019. AUTOINCREMENT keeps its high-water mark in `satsavi_sequence`

Status: accepted (owner approved SQLite `sqlite_sequence` semantics)
Date: 2026-12-12

## Context

`AUTOINCREMENT` was parsed and ignored: rowids came from `max(rowid) + 1`, so deleting the largest row let a
later insert reuse its rowid, which SQLite guarantees never happens (PLAN W5.6). SQLite keeps the largest rowid
ever used per table in an ordinary table, `sqlite_sequence(name, seq)`, created on first use.

## Decision

- `CREATE TABLE` with an `AUTOINCREMENT` column creates `satsavi_sequence(name,seq)` in the table's database
  (main, temp or attached, as SQLite's `sqlite_sequence`; attached and temp since PLAN W6.10) when it
  does not exist yet, in the same program: a b-tree plus a normal `table` catalog row with SQL
  `CREATE TABLE satsavi_sequence(name,seq)` (`AutoincrementSequence.EmitCreateIfMissing`). It is an ordinary
  table: readable and writable by SQL, copied by VACUUM, listed in the catalog. No page, header or catalog format
  changes; files without it open as before and older builds read it as a user table.
- AUTOINCREMENT is accepted only on a rowid table's single-column INTEGER PRIMARY KEY (SQLite's messages:
  "AUTOINCREMENT is only allowed on an INTEGER PRIMARY KEY", "AUTOINCREMENT not allowed on WITHOUT ROWID
  tables"; a bare `AUTOINCREMENT` is a syntax error).
- INSERT into such a table reads the table's `seq` once at statement start, allocates each new rowid as
  `max(NewRowid, seq + 1)`, raises `seq` to every rowid it stores (explicit values included) and writes the row
  back before `Halt`, so the update commits or rolls back with the statement.
- DROP TABLE deletes the table's row and ALTER TABLE RENAME renames it. `satsavi_sequence` cannot be dropped or
  altered, and a user table of that name cannot be created before the engine creates it.

## Consequences

- A table created with AUTOINCREMENT by an older build (no `satsavi_sequence` in the file) keeps the old
  `max(rowid) + 1` allocation until a new AUTOINCREMENT table creates the sequence table; after that its row is
  created by its next INSERT with `seq` starting from the current maximum.
- Reaching the largest rowid does not fail with SQLITE_FULL as SQLite does.
- The engine still treats `INT PRIMARY KEY` (not only `INTEGER PRIMARY KEY`) as a rowid alias, so it accepts
  AUTOINCREMENT there where SQLite does not.
