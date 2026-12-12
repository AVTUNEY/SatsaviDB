# ADR-0014. Foreign key enforcement follows SQLite

Status: accepted
Date: 2026-12-12

## Context

Foreign keys parsed every clause but enforced few of them (PLAN W5.9). Enforcement was on by default, while
SQLite ships with `PRAGMA foreign_keys` off. Child-side checks assumed the parent key was the parent's rowid and
that every key had one column (table constraints were split into one key per column). Parent-side checks scanned
child tables with cursor numbers allocated from 0, the DML statement's own table cursor, so a RESTRICT or NO
ACTION delete could pass, CASCADE / SET NULL / SET DEFAULT did not maintain child indexes or fire child triggers,
and the rowid fast paths for DELETE and UPDATE skipped parent-side checks entirely. `PRAGMA foreign_key_check`
returned nothing (an empty table filter skipped every table) and at most one row.

## Decision

- `PRAGMA foreign_keys` is off on every new connection (`DatabaseSchema.ForeignKeysEnabled`), as in SQLite.
  This is an intentional behavior change approved by the owner; applications must enable it per connection.
- `ForeignKeyInfo` holds one constraint with all child columns and the named parent columns (empty: the parent
  primary key, `TableInfo.PrimaryKeyColumns`). The parent key must be the INTEGER PRIMARY KEY, a unique index
  on exactly those columns, or the declared primary key; otherwise DML on either side fails with SQLite's
  `foreign key mismatch - "child" referencing "parent"`.
- Child side (INSERT, and UPDATE of a child key column): after the row is written, a key with no NULL column
  must find a parent row (rowid seek, unique-index probe, or primary-key scan); failure halts with
  SQLITE_CONSTRAINT_FOREIGNKEY, or counts a deferred violation for DEFERRABLE INITIALLY DEFERRED keys.
  Checking after the write lets a row reference itself.
- Parent side (DELETE, and UPDATE that changes a key column): RESTRICT is checked before the write and fails
  with SQLITE_CONSTRAINT_TRIGGER, as SQLite reports it; CASCADE, SET NULL and SET DEFAULT run after the write as
  nested DELETE/UPDATE statements through the trigger mechanism (`VCallStmt`), so child indexes, triggers,
  further foreign keys and chains of cascades behave like ordinary statements; NO ACTION is checked after the
  actions, so a row that only references itself can be deleted.
- A key that is not satisfied when its row is written is recorded with a query that finds orphans (`FkCheck`,
  `SatsaviConnection.RecheckForeignKey`) and checked again at the end of the statement, or at COMMIT for deferred
  keys. `DeferredFkViolations` is the number of recorded deferred keys. A failing COMMIT keeps the transaction open.
  (Until 2026-12-12 violations were counted, and NO ACTION was checked per row.)
- `PRAGMA foreign_key_list` reports one row per column with SQLite's ids and action names; `foreign_key_check`
  is compiled into a query over every key.

## Consequences

- Existing callers that relied on enforcement without enabling the pragma lose it; `ForeignKeyTests` now enables
  it explicitly.
- SQLite counts violations, so removing an orphan that existed before enforcement was enabled can hide a new one in
  the same statement or transaction. Here every recorded key is checked, and the new violation is reported.
- Parent-key comparisons do not apply the parent column's affinity or collation.
- Rows removed by REPLACE run the same RESTRICT checks and ON DELETE actions as DELETE; their NO ACTION checks run
  after the new row is written, so a replacement that keeps the key passes (`ReplacedRowEmitter`).
- A nested action statement is compiled per parent row (trigger bodies bake OLD/NEW values in as literals), so
  cascades over many rows are slow.
