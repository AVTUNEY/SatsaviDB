# ADR-0018. Statement-level rollback

Status: accepted
Date: 2026-12-12

## Context

A statement that failed after it had written (a UNIQUE violation found by `IdxInsert` after the table row
was stored, a later row of a multi-row INSERT, an UPDATE that collides on its second row, a failing trigger)
kept its partial writes (PLAN W5.2). In autocommit mode nothing rolled back after an exception, so the next
statement committed them; inside an explicit transaction a `Halt` error rolled back the whole transaction
while the connection still reported it as open; trigger bodies committed the outer statement's partial work
at their own `Halt`. SQLite undoes exactly the failed statement and keeps the rest of the transaction.

## Decision

- The executor owns a statement scope (`VdbeExecutor.StatementScope.cs`), opened by the main-database
  `Transaction` op. A write statement inside an explicit transaction, or one that joins a write transaction
  already open (trigger bodies, nested action statements), opens a pager savepoint named per nesting level.
- `Done` releases the savepoint. `Error`, or any exception except a simulated crash, closes the program's
  B-tree cursors and rolls back to the savepoint, or, for an autocommit statement that started the
  transaction, rolls back the whole transaction; in-memory index state is reloaded afterwards.
- A statement that joined an open write transaction never commits at `Halt`.
- Constraint halts carry SQLite's conflict action: OR FAIL keeps the statement's earlier rows (and commits
  them in autocommit), OR ROLLBACK ends the transaction, ABORT undoes the statement.
- Compilers may mark a program `SkipsStatementJournal` only when it cannot fail after its first write
  (single-row INSERT into a table without unique indexes, triggers or foreign keys; rowid fast-path UPDATE
  and DELETE on unreferenced tables), because a savepoint costs a `PagerSavepoint` and one page copy per page
  first written by the statement (about 1.9 KB/row for bulk single-row inserts in a transaction otherwise).

Details, ordering rules and tests: `docs/modules/execution/statement-atomicity.md`.

## Consequences

- Failed statements are atomic in every journal mode; transactions survive a failed statement as in SQLite.
- Writes to attached databases are not covered by the statement savepoint.
- A storage error inside a program that skipped the statement journal can still leave a partial write
  inside an explicit transaction.
