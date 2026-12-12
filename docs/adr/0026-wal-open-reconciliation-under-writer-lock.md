# ADR-0026. Reconcile `-shm` on WAL open only under the writer lock

Status: proposed (changes WAL visibility rules; needs owner approval)
Date: 2026-12-12

## Context
PLAN W5.52: `ConcurrentOpenTests` (WAL) failed about 3 times in 60 runs with `commit failed: Busy`, and
sometimes a row whose `INSERT` had returned success was missing (96 expected, 95 found).
`BackgroundWalCheckpoint_MultipleWritersShareSchedulerAndPreserveCommits` failed the same two ways, because
the background checkpointer opens a new connection for every run. Reproduction on the integration tip: 11 of
240 `ConcurrentOpenTests` runs (4 in parallel) failed, 8 with `Busy` and 3 with a lost committed row; 6 of
200 background-checkpoint runs (8 in parallel) failed, 3 with `Busy` and 3 with 79 of 80 rows.

`Wal.Open` scanned the WAL first and read the published `-shm` state afterwards, then reconciled without
the writer lock:
- If a commit was published between the scan and the read, the published frame was past the scan, so the
  opener treated `-shm` as foreign, bumped the generation and published its shorter scan. The commit
  vanished for every connection, its own writer included, and the next writer overwrote its frames.
  Forced deterministically by `WalOpenReconciliationRaceTests` (the writer no longer saw its own row).
- If the scan included frames of a staged group-commit batch, the opener could take the writer lock in the
  window where the committers had released it and publish those frames before the leader's fsync (W1
  violated); the leader's promotion then failed its base check and participants got `Busy`.
- A fresh header could be written without any lock.

## Decision
- `Wal.Open` reads the published state before scanning. Frames are written before they are published, so
  the scan covers every published frame of that generation.
- It changes the published state only while holding the cross-process writer lock (taken with zero
  timeout, or already held by the opening connection's writer lease): publishing an unpublished tail
  (after re-reading the state and re-scanning) or initialising an index that does not describe the WAL
  (new header, generation + 1). Without the lock it trims its view to the published head or, when the
  index does not describe the WAL, retries for up to 1,000 rounds and then returns `Busy`.
- An unpublished tail is never published while a staged batch is live: owned by another live process, or
  by this process while one of its connections is inside group commit (`DatabaseEnvironment`
  in-flight count, taken before the committer releases the writer role).
- A commit whose group-commit or direct-commit hook fails clears its own staged header when it is still the
  newest and trims its local frame index to the published head (`Wal.ForgetUnpublishedCommit`).

This is SQLite's rule that the wal-index is rebuilt only under an exclusive lock and that a connection
never shortens a valid published header.

## Consequences
- After the fix: 640 `ConcurrentOpenTests` runs (240 at 4 and 400 at 8 in parallel) and 200
  background-checkpoint runs at 8 in parallel passed. Tests: `WalOpenReconciliationRaceTests`,
  `GroupCommitFailureTests`, the existing crash-recovery suite (a tail synced by a crashed writer is still
  recovered on reopen).
- An opener that finds an inconsistent index while another connection holds the writer role waits for it,
  bounded at about one second, instead of overwriting it.
- Still open: a staged batch whose group commit failed for a reason other than a failed fsync (which
  already truncates the batch) keeps its frames in the WAL until the next writer overwrites them; only
  foreign-process interference reaches that path now.
