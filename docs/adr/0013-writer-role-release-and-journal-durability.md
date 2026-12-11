# ADR-0013. Writer role release per statement and rollback-journal durability fixes

Status: accepted
Date: 2026-12-12

Approved fixes from PLAN W5 that change locking or sync behaviour. Each section states the old
behaviour, the decision and its tests.

## 1. The writer role is released at the end of every autocommit statement (W5.20)

### Context
`SatsaviCommand` passed `retainForConnection: !_isDmlStatement` to `EnterWriterGate`, so after an
autocommit `CREATE`, `DROP` or `ALTER` the connection kept the in-process writer ticket and the
cross-process writer lock until it next ran a reader (`YieldWriterOwnership`) or closed. Every other
connection's write failed with `Busy` ("another connection owns this database's writer role") meanwhile.
In WAL FULL the group-commit path released the role during commit anyway, so only rollback modes and WAL
NORMAL were affected. Retention was introduced when the writer gate reopened the B-tree on each entry
("page-image WAL records cannot yet merge independently rebased autocommit writers"); DML moved to
transient leases later and DDL kept the old behaviour. No test depended on it. A failed
`BEGIN IMMEDIATE`/`EXCLUSIVE` also kept the role, and a failed `BEGIN EXCLUSIVE` left the pager in the
writer state holding RESERVED, so the next statement of that connection silently became a writer.

### Decision
- `EnterWriterGate` retains the lease only inside an explicit transaction; every autocommit statement,
  DDL included, releases it when the statement (or its reader) ends. The `retainForConnection`
  parameter is removed.
- The orderings retention could have protected are kept by existing steps: a DDL records its own schema
  cookie (`ObserveOwnSchemaCookie`) before the lease is disposed, and a writer re-entering the gate
  rebases through `DatabaseEnvironment.Attach` and the schema check of ADR-0012.
- `BeginTransactionDirect` releases the read snapshot and the writer role when `BeginTrans` fails.
  `Pager.Begin` giving up on EXCLUSIVE unlocks to SHARED and returns to the reader state, as SQLite does.

### Consequences
`Concurrency/WriterRoleReleaseTests`. A connection that runs many DDL statements in a row takes the
writer turn once per statement, like DML.

## 2. `journal_mode=MEMORY` keeps the journal in memory (W5.18)

### Context
`JournalPage` wrote `<db>-journal` on disk in MEMORY mode, while `SharedLock` skipped
`RecoverFromJournalIfNeeded` for MEMORY and OFF. A connection in either mode therefore read around a hot
journal (its own after a crash, or one left by a crashed DELETE-mode writer) and saw a torn or uncommitted
database. SQLite keeps the MEMORY journal in memory, documents that a crash during commit may corrupt the
database, and rolls back hot journals whatever the reading connection's mode.

### Decision
- MEMORY opens an `InMemoryJournalFile` (internal, random-access, same record format). Rollback and
  savepoint playback read it; finalisation and deletion never touch the disk for it.
- Hot-journal recovery runs in every non-WAL mode, including MEMORY and OFF.
- `CommitPhaseTwo` deletes a disk journal in every mode other than TRUNCATE and PERSIST, so a disk journal
  opened before a switch to MEMORY or OFF is not left behind as a hot journal.
- Durability contract documented in `docs/operations.md` and `docs/modules/storage/rollback-journal.md`.

### Consequences
MEMORY no longer writes the journal file (faster, as intended) and a crash in MEMORY mode can leave the
database torn, as in SQLite. Tests: `Durability/JournalPlaybackDurabilityTests` (in the durability gate).

## 3. Sync the database after journal playback (W5.19)

### Context
Hot-journal recovery (`RecoverFromJournalIfNeeded`) and in-process rollback (`Pager.Rollback`) wrote the
before-images back and then deleted, truncated or zeroed the journal without syncing the database. A power
cut after the journal was gone could keep the uncommitted pages the replay had undone. With a VFS that drops
unsynced database writes (`JournalPlaybackDurabilityTests.UnsyncedDatabaseLossVfs`) all 119 uncommitted
rows survived recovery and power loss. A second defect: when deleting the journal failed at commit,
`DeleteJournal` had already closed it, so the following rollback replayed nothing and the commit reported
as failed stayed in the database even without a power cut. A failed replay also deleted the journal.

### Decision
- Recovery and rollback sync the database (`SyncDatabaseAfterPlayback`; skipped only with synchronous OFF,
  as SQLite does) before finalising the journal. Rollback syncs only when the transaction had already
  written the database file (`_dbFileModified`), so an ordinary ROLLBACK costs no fsync.
- Rollback reopens the disk journal when a failed finalisation closed it.
- If replay or sync fails, the journal stays on disk as a hot journal and the locks are released, so the next
  reader recovers it; a failed delete during rollback also releases the locks.

### Consequences
One extra database fsync per hot-journal recovery and per rollback of a commit that failed after writing
the database. Tests: `PowerLoss_AfterHotJournalRecovery_KeepsRolledBackDatabase`,
`PowerLoss_AfterRollbackOfFailedCommit_KeepsRolledBackDatabase` (DELETE and TRUNCATE).
