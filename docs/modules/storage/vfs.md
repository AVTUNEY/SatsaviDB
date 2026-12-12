# Virtual file system

**Purpose.** Abstracts file access so the pager and WAL can run on the OS file
system, in memory, or through wrappers that count or inject faults. The
contract is public (`SatsaviDB.IO`), so applications can supply their own.

**Folder / namespace.** `src/SatsaviDB/Storage/VirtualFileSystem/`, namespace
`SatsaviDB.IO`: `IVirtualFileSystem.cs`, `IVirtualFile.cs`, `FileControlOp.cs`
(op codes, `DeviceCharacteristics`, `SyncFlags`, `AccessType`),
`DefaultVfs.cs`, `MemoryVfs.cs`, `CountingVfs.cs`,
`FaultInjectingVfs.cs` (internal), `VfsRegistry.cs`.

**Depends on / used by.** Used by `Pager` (database file, journal) and `Wal`
(`-wal`). Not used by `WalIndexFile` (`-shm` and its lock files), which opens
files directly. Selected in `SatsaviConnection.OpenStorage`.

## How a VFS is chosen

`SatsaviConnection.OpenStorage`:
- `:memory:` -> `SatsaviConnection.VirtualFileSystemFactory?.Invoke(":memory:")`
  or `MemoryVfs.Instance`. The pager opens no file for memory databases, so
  the VFS is effectively unused.
- Otherwise -> `VirtualFileSystemFactory?.Invoke(path)` or, by default, a new
  `CountingVfs(new DefaultVfs(), metrics)` per connection.
- Either way the VFS is registered with `VfsRegistry.Register(vfs,
  makeDefault: true)`.

`VirtualFileSystemFactory` is a **static** property: one factory for the whole
process, also used by the background checkpoint connection created in
`DatabaseEnvironment.RunBackgroundCheckpointWorker`.

## Contract actually relied on

| Member | Engine use | Required semantics |
|--------|-----------|--------------------|
| `Open(path, flags, ...)` | DB (`MainDb|ReadWrite|Create`, or `ReadOnly|MainDb`), journal (`ReadWrite|Create|Exclusive|MainJournal`, recovery `ReadOnly`), WAL (`ReadWrite|Create|Wal`) | Non-null file on `OK`; create only with `Create` |
| `Delete(path, syncDir)` | Journal finalisation with `syncDir: true` | Commit point for DELETE mode; must be durable when `syncDir` |
| `Access(path, Exists)` | Detect `-journal` and `-wal` | |
| `GetLastError` | Diagnostics in exceptions | |
| `IVirtualFile.Read` | All page/frame reads | On a short read, copy the prefix, zero the tail, return `IoErrShortRead` (pager treats it as an all-zero page) |
| `Write` | Pages, frames, journal records | `OK` means every byte accepted |
| `Truncate` | WAL undo/reset, TRUNCATE journal | |
| `Sync(flags)` | Journal, DB, WAL | `SyncFlags.Full` must reach stable storage; `Normal` may be weaker |
| `FileSize` | Page count, journal and WAL bounds | |
| `Lock`/`Unlock` | Pager lock levels | Must enforce the `LockType` compatibility rules across all handles that share the file |
| `CheckReservedLock` | Hot-journal detection | True if any handle holds RESERVED or higher |
| `Dispose` | Close | Release locks |
| `IVirtualFileSystem.Randomness` | Super-journal names (`MultiDatabaseCommit`) | Fill the span; names are retried while one exists |
| `Open(OpenFlags.SuperJournal \| Create)` + `Sync(Full)` | Multi-file commit ([ADR-0020](../../adr/0020-attached-database-transactions-and-super-journal.md)) | After the first full sync the file's directory entry must be durable (`DefaultFile.SyncCreatedSuperJournalDirectory`) |

Not called by the engine: `ShmMap`, `ShmLock`, `ShmBarrier`, `ShmUnmap`,
`Fetch`, `Unfetch`, `FileControl`, `SectorSize`, `DeviceCharacteristics`,
`Sleep`, `CurrentTimeInt64`, `FullPathname`, `MaxPathLength`.

## Implementations

| Type | Visibility | Behaviour |
|------|-----------|-----------|
| `DefaultVfs` / `DefaultFile` | public / internal | `FileStream` + `RandomAccess` I/O; `WriteThrough` for `MainDb`/`MainJournal`; `Sync(Full)` = flush + `fsync`/`FlushFileBuffers`; `Delete(syncDir)` fsyncs the directory (no-op on Windows); disk-full mapped to `Full`; locks via `FileLockTable` + `CrossProcessFileLock` (main DB only); `Exclusive` open flag maps to `FileShare.None`; the first `Sync` of a file created with `SuperJournal` also fsyncs its directory. Paths `:memory:`/null or `OpenFlags.Memory` return a store-less `MemoryFile` whose reads fail |
| `MemoryVfs` / `MemStore` / `MemoryFile` | public / internal | Paths starting with `/` are named, shared, ref-counted stores in a static dictionary; any other path gets a private store. In-process locks per store. `Sync` is a no-op. `FileControlOp.SizeLimit` sets a maximum size (`Full` beyond it) |
| `CountingVfs` | public | Pass-through wrapper incrementing `CountingVfsMetrics` (open/read/write/sync/... counts and bytes) |
| `FaultInjectingVfs` | internal | Deterministic: one armed `FaultIoRule` (operation, Nth occurrence, file role, effect: error, short read, short write, torn write, optional growth-only), and a full `FaultIoEvent` replay log. File role is classified from open flags or `-wal`/`-shm`/`-journal`/`-mjXXXXXXXX` (super-journal) names |

## Writing a custom VFS

1. Implement `IVirtualFileSystem` (unique `Name`) and `IVirtualFile`. Start
   from `CountingVfs` if you only need to wrap `DefaultVfs`.
2. Honour the semantics in the table above, especially short reads, `Sync(Full)`,
   durable `Delete(path, true)`, and lock compatibility across handles and
   processes. Without correct `Lock` and `CheckReservedLock`, rollback-mode
   recovery can replay a live writer's journal.
3. Install it with `SatsaviConnection.VirtualFileSystemFactory = path => ...`
   before opening connections. The factory receives the data source string.
4. Remember that `-shm`, `-shm.coord-lock` and `-shm.writer-lock` are always
   created on the real file system next to `Path.GetFullPath(dataSource)`
   (`WalIndexFile`), and `DatabaseEnvironment` creates them for every non-memory
   data source even in rollback mode. The directory must exist and be
   writable.
5. Test with `tests/SatsaviDB.Tests/Infrastructure/VfsExtensionContractTests.cs`
   as a template, and wrap your VFS in `FaultInjectingVfs` in internal tests.

## Process-wide state

| Field | Key | Holds | Cleared | Cross-database effect |
|-------|-----|-------|---------|-----------------------|
| `VfsRegistry._list` (+ `_mutex`) | `IVirtualFileSystem.Name` | Registered VFS objects | `Unregister`; each `Register` replaces by name | Every `Open` makes its VFS the default; the engine never calls `VfsRegistry.Find`, so it is informational only |
| `MemoryVfs.Instance` | - | Singleton | Never | |
| `MemoryVfs._shared` (+ `_lock`) | Path starting with `/`, `Ordinal` | Shared `MemStore` | `ReleaseShared` at refcount 0, or `Delete` | Any connection in the process opening the same `/name` through `MemoryVfs` sees the same bytes |
| `VfsErrorState.t_lastError` | `[ThreadStatic]` | Last `HResult`/errno | Overwritten | Per thread, shared across connections on that thread |
| `FileLockTable`, `CrossProcessWriterTable`, `CrossProcessFileLock._nextSharedSlot` | see [concurrency-and-locking.md](concurrency-and-locking.md) | | | |

## Tests

`tests/SatsaviDB.Tests/Durability/FaultInjectingVfsTests.cs`, `WalIoFaultTests.cs`,
`StorageRecoveryTests.cs`; `tests/SatsaviDB.Tests/Infrastructure/VfsExtensionContractTests.cs`;
`tests/SatsaviDB.Tests/Storage/MemoryDatabaseStorageTests.cs`.

## Known issues and risks

- `FaultFileRole.WalIndex` can never be injected because `-shm` I/O bypasses the
  VFS.
- `DeviceCharacteristics.Sequential` and `SafeAppend` share the value `0x200`
  (`FileControlOp.cs`).
- `MemoryVfs` and `MemStore` ignore `OpenFlags.Exclusive` and `ReadOnly`, and
  `MemStore` casts offsets to `int`, so stores above 2 GiB are not supported.
- `DefaultVfs.IsLocked` treats any `IOException` whose message contains "lock"
  as `Busy`.
