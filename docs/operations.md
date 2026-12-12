# SatsaviDB operations guide

## Recommended configuration

- Use WAL for read-heavy concurrent workloads.
- Keep `SatsaviDurabilityMode.Full` for durable production data.
- Set a non-zero `BusyTimeout` appropriate to the application's latency budget.
- Keep automatic checkpointing enabled and set `WalMaxFrames` as a hard
  backpressure limit.
- Use separate connections for concurrent work; a connection intentionally
  rejects overlapping operations.
- Monitor `GetHealthSnapshot()` and `GetStorageMetrics()`.

## Health states

- `ok`: no known checkpoint or WAL pressure.
- `checkpoint-delayed`: checkpoints have been busy and the WAL passed the soft
  checkpoint threshold.
- `checkpoint-failures`: a background checkpoint failed.
- `wal-backpressure`: the hard WAL frame limit was reached.

Treat every state except `ok` as actionable. Persistent checkpoint delay normally
means a long-lived reader is pinning an old WAL snapshot.

## Backup and restore

`BackupDatabase` creates a consistent staged backup and atomically replaces the
specified backup file. Do not run it from a connection with an active explicit
transaction. Store backups on another failure domain and periodically restore
them with `RestoreDatabase`; a copy that has never been restored is not a proven
backup.

Restore only into a new path. Restore validates the header and runs an integrity
check before publishing the destination. Switch application configuration after
validation instead of overwriting the live database.

## Disk full or I/O error

1. Stop new writes; do not repeatedly retry a failed commit on the same
   connection.
2. Preserve the database, journal, WAL, lock, and WAL-index files together.
3. Restore free space or correct the underlying storage fault.
4. Reopen with `VerifyIntegrityOnOpen = true`.
5. Run `PRAGMA integrity_check` and verify the application's external commit
   ledger before resuming writes.
6. Restore from a verified backup if the engine reports corruption.

An operation that returned an error must not be reported to the application as
committed. In `FULL` mode, a successfully acknowledged commit is expected to
survive recovery within the qualified storage profile.

## Rollback journal modes

`DELETE` (default), `TRUNCATE` and `PERSIST` keep before-images in
`<db>-journal` and survive a crash or power cut at any point of a commit
(synchronous `FULL`). `PRAGMA journal_mode=MEMORY` keeps the journal in memory,
as SQLite does: `ROLLBACK` and failed commits still restore the database, but a
crash or power cut during a commit can leave the database corrupt, because no
journal survives to undo a partly written commit. `OFF` keeps no journal at all:
`ROLLBACK` still works because uncommitted pages never reach the file, but a
commit that fails or is interrupted part way cannot be undone. Use `MEMORY` and
`OFF` only for data that can be rebuilt.
A connection in any of these modes still rolls back a hot journal left by a
crashed connection that used `DELETE`, `TRUNCATE` or `PERSIST`.

## Attached databases

A transaction that writes several attached files commits them atomically only when every written file
uses `DELETE`, `TRUNCATE` or `PERSIST` with synchronous on and the main database is a file: the commit
then goes through a super-journal `<main>-mjXXXXXXXX` (ADR-0020). If any written file uses WAL, a
`MEMORY` or `OFF` journal, or the main database is `:memory:`, each file is atomic on its own and a
crash can leave one file committed and another not, as in SQLite. Keep the database, journal and
`-mj` files together when copying files after a crash. A leftover `-mj` file whose child journals are
gone holds only file names and can be deleted.

## WAL growth

Inspect active readers when WAL frames continue growing. A reader holding an old
snapshot prevents truncating checkpoints. Allow the reader to complete, then run
a FULL or TRUNCATE checkpoint. Do not delete a live WAL file manually.

## Published limits

The constants in `SatsaviLimits` are parser and format ceilings, not recommended
operating targets. Important v1 ceilings include 2,000 columns, 32,766 variables,
500 compound-select terms, 1,000 expression depth, 65,536-byte pages, ten attached
databases, and `0xFFFFFFFE` pages. Qualification workloads should remain well
below these ceilings unless specifically testing limit behavior.
