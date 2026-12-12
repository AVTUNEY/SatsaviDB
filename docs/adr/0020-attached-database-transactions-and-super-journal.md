# ADR-0020. Attached databases join the transaction; super-journal for multi-file commits

Status: accepted (owner approval for transaction and commit changes, PLAN W5.40)
Date: 2026-12-12

## Context
ADR-0017 item 1: writes through `ATTACH` opened write cursors on the attached `BTree`, but autocommit,
`COMMIT`, `ROLLBACK`, savepoints and statement rollback only touched the main B-tree. Closing the
connection rolled the attached transaction back, so every write to `aux.x` was lost. Attached writes
also bypassed the attached file's writer gate (in WAL mode the gate is the only writer exclusion, L2 in
`docs/modules/storage/concurrency-and-locking.md`).

SQLite: each attached B-tree has its own transaction; `OP_Transaction` begins it per database;
`vdbeCommit` runs phase one on every written B-tree, then phase two. When more than one file with a
rollback journal (DELETE, TRUNCATE, PERSIST; synchronous not OFF) was written and the main database is a
file, it first writes a super-journal (`<main>-mjXXXXXXXX`) listing the child journals; each child
journal records the super-journal name; deleting the super-journal is the commit point. A hot journal
that names a missing super-journal belongs to a committed transaction and is not played back. WAL
databases are atomic per file only (SQLite documents this for ATTACH).

## Decision
1. **Participation.** A statement joins every attached database its program references
   (`VdbeExecutor.JoinReferencedAttachedDatabases`, at the `Transaction` opcode, before any cursor is
   open; a cursor opened later joins lazily in `ResolveCursorBtree`). A write join takes the attached
   file's writer gate (`SatsaviConnection.AcquireAttachmentWriterLease` on the attached storage
   connection, same queue, cross-process lock and snapshot refresh as the main gate), begins the write
   transaction, opens every savepoint the main pager has open (`Pager.SavepointNames`) and checks the
   schema cookie against the one this connection last observed (mismatch: `Schema`, "database schema
   has changed"). `BEGIN IMMEDIATE/EXCLUSIVE` joins every attached database for writing, as SQLite does.
2. **Statement and user savepoints** are mirrored on every attached database in a write transaction
   (`BeginAttachedSavepoint`, `ReleaseAttachedSavepoint`, `RollbackAttachedSavepoint`).
3. **Commit** (`SatsaviConnection.CommitDatabases` → `MultiDatabaseCommit.Commit`): writers are ordered
   file databases with a rollback journal first, then other file databases (WAL, journal OFF/MEMORY),
   then in-memory databases, so a failure in a step that cannot be undone happens last. With two or
   more journaled writers and a file main database a super-journal is created, synced (and its
   directory synced, `DefaultFile.SyncCreatedSuperJournalDirectory`), every journaled child writes a
   trailer naming it (`Pager.WriteSuperJournalTrailer`, before `SyncJournal`), all phase ones run, the
   super-journal is deleted with a directory sync (commit point), then all phase twos run. A phase-two
   failure after the commit point is reported as `CleanupFailed` and the pager is cleaned up without
   playback; the commit succeeded. Any failure before the commit point rolls back every database.
4. **Journal trailer** (rollback journal only): after the last record, `SVSUPRJ1` magic (8 bytes),
   name length (4, big endian), byte-sum checksum of the name (4), UTF-8 name. Hot-journal recovery
   (`Pager.RecoverFromJournalIfNeeded`) and in-process rollback (`Pager.IsCommittedBySuperJournal`) skip
   playback when the named super-journal is missing; after a playback the super-journal is deleted when
   no child journal still names it (`Pager.DeleteSuperJournalIfUnreferenced`; a child that cannot be
   read counts as naming it).
5. **Read snapshots** of attached databases end with the statement outside explicit transactions
   (`EndAttachedReadTransactions`, `EndAttachedAutocommitState` at `ExitOperation`, which also rolls back
   and releases anything an aborted autocommit statement left behind).
6. **DETACH** fails with "database X is locked" while the database has a transaction, as SQLite.

## Consequences
- Writes through ATTACH are durable and commit or roll back with the main database
  (`AttachedDatabaseTransactionTests`, differential against SQLite, close/reopen, second connection,
  concurrent writers through two main databases). Crash points and I/O faults in a two-file commit
  recover both files to the same transaction (`MultiDatabaseCommitRecoveryTests`, in the durability gate).
- Atomicity across files holds only when every written file uses DELETE, TRUNCATE or PERSIST with
  synchronous on and the main database is a file. A WAL, MEMORY- or OFF-journal file, or an in-memory main
  database gives per-file atomicity only, like SQLite (`docs/operations.md`).
- Journal format: older builds ignore the trailer and would play back a child journal of a committed
  multi-file transaction after a crash. Mixed-version crash recovery of multi-file commits is unsupported.
- A crash after the super-journal was created but before any child synced its journal leaves an unused
  `-mj` file next to the main database (child journals with record count -1 are deleted without
  playback, J5). It holds only journal names and is safe to delete.
- Lock order across files: a statement takes the main writer gate, then attached gates in attach order.
  Two connections that attached the same files in different orders can wait on each other until the busy
  timeout (`Busy`), as in SQLite.
