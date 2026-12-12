# VFS extension point (`SatsaviDB.IO`)

Part of the [public API contract](README.md). How the engine uses each member,
and the built-in implementations, are described in
[`docs/modules/storage/vfs.md`](../modules/storage/vfs.md).

## Plugging in a VFS

- Implement `IVirtualFileSystem` and `IVirtualFile`. Return `ResultCode`
  values for ordinary storage failures instead of throwing.
- Install it with `SatsaviConnection.VirtualFileSystemFactory = path => vfs;`
  before `Open()`. The factory is process wide and receives the data source
  string; it is also called with `":memory:"` for in-memory opens. When it
  returns `null`, the built-in `CountingVfs(new DefaultVfs())` is used. I/O
  counters in `GetStorageMetrics()` are only populated for the built-in VFS.
- `MemoryVfs.Instance` shares stores between opens of the same path when the
  path starts with `/`. The store is released after the last handle closes.
- `CountingVfs(inner, metrics)` wraps any VFS (its name is
  `"counting-" + inner.Name`) and counts calls and bytes into the public
  fields of `CountingVfsMetrics`; `null` arguments throw
  `ArgumentNullException`.
- `VfsRegistry` is a process-wide registry keyed by `Name` (ordinal).
  `Register(vfs, makeDefault)` replaces an entry of the same name;
  `Find(null)` returns the default (first) entry. Opening a connection
  registers the VFS it used as the default.
- Contract tests: `VfsExtensionContractTests`.

## `IVirtualFileSystem` contract

Implementations may be called by several connections at once and must make
shared state thread-safe. Caller buffers are valid only during the call.

| Member | Contract |
|---|---|
| `Name` | Unique registry name |
| `MaxPathLength` | Maximum supported normalized path length |
| `Open(path, flags, out file, out flagsOut)` | Return `OK` only with a non-null file; report the flags actually granted in `flagsOut`. Never create a missing named path unless `OpenFlags.Create` is set |
| `Delete(path, syncDir)` | Delete the file; when `syncDir` is true, make the deletion durable by syncing the containing directory |
| `Access(path, access, out result)` | Test `AccessType.Exists`, `ReadWrite` or `Read` |
| `FullPathname(path, out fullPath)` | Canonical absolute form of the path |
| `Randomness(buf)` | Fill the whole buffer with random bytes |
| `Sleep(microseconds)` | Block for at least that many microseconds when supported |
| `CurrentTimeInt64(out unixMs)` | Current Unix time in milliseconds |
| `GetLastError()` | Implementation-specific code of the most recent error; surfaces as `SatsaviException.NativeErrorCode` |

## `IVirtualFile` contract

Offsets and lengths are in bytes. For reads and writes `count` is
non-negative and at most the span length, and `offset` is non-negative.
Implementations must preserve lock transitions and sync ordering across
processes where the backing store supports it. `Dispose` releases the file
and every lock, mapping and OS resource it holds.

| Member | Contract |
|---|---|
| `Read(buf, count, offset)` | Read exactly the range. On a short read copy the available prefix, zero the unread tail and return `IoErrShortRead` |
| `Write(buf, count, offset)` | `OK` means every requested byte was accepted |
| `Truncate(size)` | Set the logical file length |
| `Sync(flags)` | Flush according to `SyncFlags`; `Full` must reach stable storage |
| `FileSize(out size)` | Current logical length |
| `Lock(lockType)`, `Unlock(lockType)` | Raise or lower the lock to that `LockType` level, enforcing compatibility across every handle on the file |
| `CheckReservedLock(out reserved)` | `true` when this or any other handle holds RESERVED or higher |
| `FileControl(op, arg)` | Implementation-specific operation (`FileControlOp` codes). The built-in files return `NotFound` for codes they do not handle |
| `SectorSize` | Device sector size in bytes |
| `DeviceCharacteristics` | Atomicity and durability capabilities of the device |
| `ShmMap(region, regionSize, extend, out memory)` | Map or obtain a WAL shared-memory region; the memory stays valid until unmap or disposal |
| `ShmLock(offset, count, flags)` | Shared-memory lock transition over the slot range |
| `ShmBarrier()` | Memory-ordering barrier for shared-memory users |
| `ShmUnmap(deleteFlag)` | Unmap shared memory, deleting its backing store when asked |
| `Fetch(offset, count, out memory)`, `Unfetch(offset, memory)` | Optionally expose a direct mapped view of a range, and release it |

The engine calls only part of this surface today (see the table in
[`docs/modules/storage/vfs.md`](../modules/storage/vfs.md#contract-actually-relied-on));
the remaining members must still be implemented.
