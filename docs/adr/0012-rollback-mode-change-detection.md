# ADR-0012. Rollback-mode change detection through the header change counter

Status: accepted
Date: 2026-12-12

## Context
In DELETE, TRUNCATE and PERSIST modes a connection found out about other connections' commits only through
the WAL snapshot version (`SatsaviConnection.RefreshReadSnapshot`), which never moves without a WAL. Data
pages were re-read once per SHARED lock (`Pager._fileReadEpoch`), but the connection schema, the pinned
page 1 (`BtShared.Page1`) and `BtShared.NPage` stayed stale. Reproduced (PLAN W5.4): A creates `t` and
inserts a row; B's `SELECT count(*) FROM t` fails with `no such table`, and B's
`CREATE TABLE IF NOT EXISTS t(x)` writes a second catalog row, after which the file no longer opens. The
same happened across processes and after a deferred `BEGIN` in WAL mode. The header change counter
(offset 24) was written once by `InitDatabasePage` and never incremented.

SQLite increments the change counter in `pager_incr_changecounter` on every rollback-mode commit that
modified the database (and copies it to version-valid-for at offset 92), compares the 16 bytes at offset
24 at the start of every read transaction (`dbFileVers`), resets the page cache when they differ, and
detects a schema change through the schema cookie under the read lock (`OP_Transaction`, `SQLITE_SCHEMA`).

## Decision
1. `Pager.CommitPhaseOne` (rollback branch), after EXCLUSIVE is held and before the journal sync, calls
   `IncrementChangeCounter` once per transaction that wrote a page: page 1 is journalled like any page,
   offset 24 is incremented and offset 92 set to the same value. WAL commits do not change it, as in
   SQLite. No byte layout changes; the fields already existed.
2. `Pager.SharedLock` without a WAL compares header bytes 24-43 (counter, page count, freelist head and
   count, schema cookie) with the last copy it saw or wrote. A difference or a hot-journal replay
   increments `Pager.ExternalChangeCount` and sets the snapshot-moved flag; the B-tree drops page 1,
   re-reads `NPage` and clears its cache. The per-lock re-read of clean pages stays, so correctness of
   data does not depend on every writer bumping the counter.
3. In rollback modes `BTree.AcquireStatementSnapshot` takes SHARED at statement start and the statement
   executes under it. The connection compares `ExternalChangeCount` with what it last observed and reloads
   the schema (cookie changed) or rebases logical state, looping until the count is stable under the
   held lock. The writer gate and `BEGIN` run the same check (`BEGIN` also in WAL mode).
4. `SatsaviConnection.ExitOperation` releases an idle read snapshot outside explicit transactions, so a
   statement that failed to compile cannot keep SHARED.

## Consequences
- A second connection or process sees DDL and data of other writers in every rollback mode; duplicate
  catalog rows from a stale `IF NOT EXISTS` check are no longer possible. Tests:
  `Concurrency/RollbackModeChangeDetectionTests`,
  `MultiProcessSafetyTests.RollbackMode_SecondProcessDdlAndUpdates_AreVisibleToOpenConnection`.
- Files written in rollback mode now carry a moving change counter, as SQLite files do; older builds
  ignore the field. A process running an older build alongside a new one does not bump the counter, so
  the new one may keep a stale schema (its data reads stay current).
- In rollback modes SHARED is taken slightly earlier (at statement start instead of the first
  `OP_Transaction`). A schema reload in that window releases and re-takes it.
- A later performance change could keep clean pages across locks when the counter is unchanged (SQLite
  does); that needs its own measurement and is not part of this decision.
