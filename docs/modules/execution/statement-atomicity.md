# Statement atomicity

**Purpose.** A statement that fails leaves the database exactly as it was before the statement started, as in
SQLite: rows, index entries and trigger writes made by the failed statement are undone, and the rest of an
explicit transaction is kept. Decision record: `docs/adr/0018-statement-level-rollback.md`.
**Folder / namespace.** `Execution/Operations/VdbeExecutor.StatementScope.cs` (`BeginStatementScope`,
`CompleteStatementScope`, `AbortStatementScope`), `Execution/Operations/VdbeExecutor.TransactionOps.cs`
(`ExecuteTransaction`), `Execution/Core/VdbeExecutor.Lifecycle.cs` (`Step`), `Api/Connection/SatsaviConnection.StatementScope.cs`
(statement savepoint names).
**Depends on / used by.** `BTree.BeginSavepoint` / `RollbackSavepoint` / `ReleaseSavepoint` / `Rollback`,
`SatsaviConnection.ReloadIndexesAfterStorageRollback`. Compilers decide `Vdbe.SkipsStatementJournal`.

## Invariants

- The statement scope opens when the program's `Transaction` op for the main database (`P1 == 0`) succeeds
  (`ExecuteTransaction` → `BeginStatementScope`). It records whether a write transaction was already open
  (`_statementJoinedWriteTransaction`): a statement that joins an open write transaction never commits it at
  `Halt`. This is what keeps trigger bodies (nested commands run by `VCallStmt`) and statements interleaved
  with an unfinished write statement from committing the outer statement's partial work.
- A write statement (`Transaction` P2 != 0) opens a statement savepoint when it runs inside an explicit
  transaction or joins an open write transaction, unless the compiler set `Vdbe.SkipsStatementJournal`.
  Savepoint names come from `SatsaviConnection.PushStatementSavepoint` (`"\u0001stmt<depth>"`, one per nesting
  level, so a trigger body's savepoint nests inside the outer statement's).
- `VdbeExecutor.Step` ends the scope: `Done` releases the savepoint (`CompleteStatementScope`); `Error`, and any
  exception escaping `ExecuteLoop`, abort it (`AbortStatementScope`). `Halt` with an error no longer rolls back
  by itself.
- Abort closes every B-tree cursor of the program first (`CloseBtreeCursorsBeforeRollback`), then:
  with a statement savepoint, rolls back to it, releases it and calls `ReloadIndexesAfterStorageRollback`;
  without one, when the statement started the transaction in autocommit mode (not `NoAutoCommit`, no explicit
  transaction, no joined write transaction), rolls back the whole transaction (`BTree.Rollback`) and reloads
  in-memory index state when data was written. A read statement failing inside an explicit transaction rolls
  nothing back (previously it rolled back the whole transaction while the connection still reported it as open).
- A failing `Halt` carries a constraint action in P2 (`ConstraintAction`, recorded in `_haltConstraintAction`,
  `EndFailedStatementScope`): `Fail` keeps the statement's earlier changes (releases the savepoint; in
  autocommit commits them), `Rollback` rolls back the whole transaction (`RollbackTransactionDirect` inside an
  explicit transaction), `Abort` (default, and every exception) undoes the statement as above.
- A nested statement (`SatsaviConnection.IsRunningNestedStatement`: trigger body or foreign-key action) never rolls
  back the transaction itself. It leaves its action in `PendingConstraintAction`, and the outermost statement
  applies it (`TakeFailureAction`, `EndStatementScopeAfterException`), so `RAISE(FAIL)`, `RAISE(ROLLBACK)` and
  `OR ROLLBACK` inside a trigger act on the statement that fired it. RAISE errors use SQLITE_CONSTRAINT_TRIGGER
  (1811). `RAISE(IGNORE)` is a successful `Halt` with `ConstraintAction.IgnoreRow`: the rest of the trigger and the
  current row are skipped, earlier changes stay (`Sql/TriggerRaiseDifferentialTests.cs`).
- Every storage rollback clears the connection's next-rowid cache (`ReloadIndexesAfterStorageRollback`,
  `RollbackIndexChanges`), so a rolled-back insert does not leave a rowid gap.
- A `PagerCrashInjectionException` (simulated crash) leaves `Step` without any rollback, so the crash leaves
  the same hot journal or WAL state a real crash would.
- `ResetExecution` and `CleanupForReuse` release an open scope (keep the statement's changes), matching a
  SQLite statement that is reset before it finishes.
- `Vdbe.SkipsStatementJournal` may only be set for programs that cannot fail after their first write. The
  compilers set it for: single-row `INSERT ... VALUES` / `DEFAULT VALUES` into a table without unique indexes,
  insert triggers, RETURNING, REPLACE or upsert (`CanSkipInsertStatementJournal`); rowid-equality UPDATE and
  DELETE on their fast paths when no foreign key references the table. Without the flag, a savepoint costs a
  `PagerSavepoint` (its `Bitvec` is sized to the database) plus one page copy per page first written by the
  statement; with it, bulk single-row inserts in a transaction allocate as before (206 B/row in a 100k-row
  probe, versus about 1.9 KB/row with a savepoint per statement).

## Process-wide state

`SatsaviConnection.StatementSavepointNames`: a static, immutable array of 32 interned savepoint names. It holds
no connection or database state. The nesting depth (`_statementSavepointDepth`) is per connection.

## Known issues and risks

- Writes to attached databases (`Transaction` P1 != 0) are not covered by the statement savepoint.
- A storage error (I/O, corruption) raised by a program that skipped the statement journal can leave a partial
  write inside an explicit transaction.

## Tests

`tests/SatsaviDB.Tests/Sql/StatementAtomicityDifferentialTests.cs` (SQLite differential transcripts in WAL,
DELETE, TRUNCATE, PERSIST and MEMORY journal modes; reopen check).
