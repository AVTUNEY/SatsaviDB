# Storage

**Purpose.** Persists tables and indexes as B-trees inside fixed-size pages,
makes commits atomic and durable with either a write-ahead log (WAL) or a
rollback journal, and coordinates readers and writers across connections and
processes. Everything above this layer (VDBE, planner, API) sees only B-tree
cursors and transaction calls on `BTree`.

**Folder / namespace.** `src/SatsaviDB/Storage/**`. Namespaces:
`SatsaviDB.Storage` (B-tree, pager, WAL, indexes, `DatabaseEnvironment`),
`SatsaviDB.Storage.Concurrency` (writer queue, group commit), `SatsaviDB.IO`
(VFS contract and implementations; public).

**Depends on / used by.** Uses `src/SatsaviDB/Infrastructure` only lightly
(`SatsaviMutex`, `SatsaviRandom`). Used by `Execution` (VDBE cursors,
`PersistentIndexStore`) and `Api/Connection` (`SatsaviConnection.Lifecycle.cs`,
`SatsaviConnection.WriterCoordination.cs`), which owns writer admission, group
commit callbacks and automatic checkpoints.

## The stack

```
SatsaviConnection (Api)                  writer gate, group-commit callback, autocheckpoint
  └─ DatabaseEnvironment (per full path)  writer queue, group commit, process slot, background checkpoint
  └─ BTree / BtShared                     cursors, cells, balance, freelist, page 1 header
       └─ Pager                           page cache, locks, transaction state machine
            ├─ PCache (IPagerCache)       in-memory pages, dirty list, LRU, write snapshots
            ├─ Wal + WalIndexFile         -wal frames; -shm published/staged state, readers
            │   or rollback journal       -journal before-images (code in Pager.cs)
            └─ IVirtualFile / IVirtualFileSystem (DefaultVfs, MemoryVfs, CountingVfs, FaultInjectingVfs)
PersistentIndexStore                      encodes secondary-index records into B-trees
```

## Files on disk

Verified by opening a file database with the default VFS (macOS): every file
below except `-journal` and `-wal` is created on first open, even in DELETE
mode, and none of them is deleted on close.

| File | Created by | Purpose | Durable? |
|------|-----------|---------|----------|
| `<db>` | `Pager.Open` via VFS (`OpenFlags.MainDb`) | Database pages | Yes |
| `<db>-journal` | `Pager.JournalPage` via VFS (`MainJournal`) | Rollback before-images; deleted/truncated/zeroed at commit | Yes (commit point) |
| `<db>-mjXXXXXXXX` | `MultiDatabaseCommit` (main database of a multi-file commit, `SuperJournal`) | Child journal names; its deletion commits a multi-file transaction | Yes (commit point) |
| `<db>-wal` | `Wal.Open` via VFS (`OpenFlags.Wal`) | Appended page frames; deleted only by `Pager.LeaveWal` when leaving WAL mode | Yes |
| `<db>-shm` | `WalIndexFile` ctor, direct `FileStream` + memory map (bypasses VFS) | Published/staged WAL state, reader and process slots, frame-map ring (71,824 bytes) | No; rebuilt from `-wal` |
| `<db>-shm.coord-lock` | `WalIndexFile.PersistentByteLock` | Short coordination lock around `-shm` updates | No |
| `<db>-shm.writer-lock` | `WalIndexFile.PersistentByteLock` | Cross-process single-writer lock | No |
| `<db>.lock` | `CrossProcessFileLock` (DefaultVfs, main DB only) | SHARED/EXCLUSIVE file-lock emulation | No |
| `<db>.lock.pending` | `CrossProcessFileLock` (non-Windows) | PENDING lock | No |
| `<db>.lock.writer` | `CrossProcessWriterTable` (non-Windows) | RESERVED lock | No |

`:memory:` databases open no file at all: `Pager.Open` skips the VFS when
`OpenFlags.Memory` is set and pages live only in the non-purgeable page cache.
`SatsaviConnection.Open` also skips `DatabaseEnvironment.Acquire` for
`:memory:`, so no `-shm` or lock files exist.

## Sub-documents

| Doc | Covers |
|-----|--------|
| [file-format.md](file-format.md) | Database header, page header, cells, varints, overflow, freelist, schema formats 4 to 6, journal/WAL/-shm byte layouts |
| [btree.md](btree.md) | `BTree`, cursors, insert/delete, split/collapse, integrity check |
| [pager-and-cache.md](pager-and-cache.md) | `Pager` state machine, `PCache`, savepoints, commit/rollback entry points |
| [wal.md](wal.md) | WAL frames, staging and publication, checkpoint modes, sync points, recovery |
| [rollback-journal.md](rollback-journal.md) | DELETE/TRUNCATE/PERSIST journal ordering and hot-journal recovery |
| [concurrency-and-locking.md](concurrency-and-locking.md) | Lock levels, writer admission, group commit, multi-process coordination, snapshot refresh |
| [connection-coordination.md](connection-coordination.md) | Connection-level schema refresh, writer-gate entry points, background checkpoints |
| [vfs.md](vfs.md) | `IVirtualFileSystem`/`IVirtualFile`, implementations, custom VFS recipe |
| [indexes.md](indexes.md) | `PersistentIndexStore` record format and in-memory index mirror |
| [../infrastructure.md](../infrastructure.md) | Process-wide pools and caches outside storage |

## Durability invariants (summary)

Each is detailed, with enforcing code, in the linked doc.

1. **No page reaches the main file before commit.** Dirty pages are never
   evicted (`PCache.MakeDirty` removes them from the LRU; `Pager.Open` passes
   no stress/spill callback). Main-file writes happen only in
   `Pager.CommitPhaseOne` (rollback mode), `Wal.Checkpoint`, and journal
   playback. See [pager-and-cache.md](pager-and-cache.md).
2. **Journal before data (rollback mode).** Before-image written in
   `Pager.JournalPage` before a page becomes writable; at commit
   `SyncJournal` precedes `WriteDirtyPages`, which precedes the database
   fsync; the journal is removed only in `CommitPhaseTwo`. See
   [rollback-journal.md](rollback-journal.md).
3. **WAL before visibility.** In FULL/EXTRA, frames are written, staged,
   fsynced, then published in `-shm`; readers only follow published state.
   See [wal.md](wal.md).
4. **WAL before copy, data before WAL reset.** `Wal.Checkpoint` fsyncs the WAL
   before copying frames, fsyncs the database file before rewriting the WAL
   header, and never resets while a reader slot is live.
5. **Recovery trusts only checksummed commit frames / journal records,** and
   journal playback is synced before the journal is removed.
   `Wal.RecoverFromExistingWal`, `Pager.RecoverFromJournalIfNeeded`,
   `Pager.Rollback`.
6. **One writer per database.** In-process FIFO ticket, then the cross-process
   writer lock, then (rollback mode) the database RESERVED lock. See
   [concurrency-and-locking.md](concurrency-and-locking.md).

## Tests and gates

- `tests/SatsaviDB.Tests/Storage/*` (B-tree, page cache, WAL index, frame map).
- `tests/SatsaviDB.Tests/Durability/*` (crash points, fault VFS, recovery,
  format fixtures).
- `tests/SatsaviDB.Tests/Concurrency/*` (writer queue, group commit,
  multi-process, isolation).
- `tools/durability-gate.ps1` runs the crash/fault subset; `tools/storage-soak.ps1`
  loops multi-process and WAL stress tests; release gates are listed in
  `docs/production-hardening.md`.
