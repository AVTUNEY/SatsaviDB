# ADR-0033. Load the schema from one snapshot

Status: proposed (bug fix, no format or public API change)
Date: 2026-12-13

## Context
`Open` and every schema reload run several internal commands: one reads the catalog, others read the statistics and
the tables whose UNIQUE indexes live in memory. Each command ended its own read transaction, so each could see a
newer commit. If another connection dropped or moved a tree in between, the later commands followed root pages that
no longer belonged to that table; `Open` then failed with an internal error.

Because the reload gave up the statement's snapshot, the connection had to take a new one and compare again, up to
100 rounds. Beside a connection that commits all the time a plain `SELECT` could fail with `Busy`, whatever the busy
timeout was.

## Decision
- `SatsaviConnection.ReadInOneSnapshot` opens one read transaction and runs the whole load inside it. While it runs, the
  connection counts as being in an explicit transaction, so the internal commands neither end the read nor refresh.
- After a reload for a statement, `BTree.EndReadKeepingSnapshot` keeps the lock and the reader slot. The statement then
  runs on the snapshot its schema was read from, and the retry loop is gone.
- `Open` and the attached-database loads release the snapshot afterwards.

## Consequences
- A statement still compiles against the schema of the snapshot it executes on (W10).
- The reader slot (WAL) or SHARED lock (rollback modes) is held during the load instead of being taken once per
  internal command. A commit in a rollback mode waits for it within its busy timeout, as for any reader.
- Evidence: opening connections beside `VACUUM` failed in 48 of 48 stress runs before and in 0 of 44 after;
  `VacuumConcurrencyTests`, `WalSnapshotRetakeSchemaTests`, `ConcurrentOpenTests`.
