# ADR-0031. Refresh the checkpointer's WAL view only under the writer lock

Status: accepted (bug fix, no format change)
Date: 2026-12-12

## Context
`Pager.Checkpoint`, `Pager.LeaveWal` and `Pager.BackupTo` called `Wal.RefreshSnapshot` and then `Wal.Checkpoint`,
which took the cross-process writer lock itself. A commit published by another process between the two calls was
missing from the checkpointer's frame list. With no registered reader the checkpoint copied only the frames it knew,
wrote a new WAL header and published an empty index, so the acknowledged commit disappeared.

`MultiProcessSafetyTests.SeededProcesses_WritersReadersAndCheckpointsPreserveEveryCommit` showed it as 300 rows instead
of 301: 5 of 96 runs failed with 8 test hosts in parallel. `WalCheckpointRaceTests` forces it without timing: a
checkpoint on a `Wal` opened before two more commits lost both in Passive, Restart and Truncate mode.

A second window existed for group commit: a staged batch is synced by its leader without the writer lock, so a
checkpoint could reset the WAL under a batch that was about to be promoted.

## Decision
- `Wal.Checkpoint` takes the writer lock (or uses the caller's), then refreshes its snapshot, and returns `Busy` if the
  snapshot still does not match the published sequence. Callers no longer refresh.
- While a live staged commit exists (`WalIndexFile.HasLiveStagedCommit`) the checkpoint copies the published frames but
  does not reset the WAL, exactly as it does for a registered reader: Passive returns OK, the other modes `Busy`.

- A reader could register after the checkpoint's reader check while pages were being copied, and then read a WAL that
  was reset under it (a transaction saw `41,42`, neither its snapshot `1,2` nor the latest `51,52`). The checkpointer
  now writes its process id into a spare `-shm` field (offset 192), issues a full fence and re-checks the readers
  before it resets; a reader registers, fences, and retries if a live process is resetting. An owner that died is
  ignored. The field is zero in existing `-shm` files, which are rebuildable caches, so no version change is needed.

## Consequences
- After the fix the same campaign passed 144 of 144 runs.
- Rule for new code: never decide what may be discarded from the WAL on a snapshot read before the writer lock was held.
- A Full, Restart or Truncate checkpoint that meets an in-flight group commit can now return `Busy`.
