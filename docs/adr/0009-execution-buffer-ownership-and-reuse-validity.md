# ADR-0009. Execution buffer ownership and reuse validity

Status: accepted (approved by the owner with the PLAN W1 fix batch, 2026-12-12)
Date: 2026-12-12

## Context
PLAN W1.1 and W1e found several ways for state to cross executions, statements, connections or databases:

- Page buffers come from `ArrayPool<byte>.Shared` and are returned with their contents. An in-memory pager
  never reads a page it has not written, so a new `:memory:` database could take page 1 of a recently closed
  file database as its own catalog. This was the intermittent "invalid root page 0" failure.
- A `Mem` with a buffer but no ownership flag was treated as owning it and written in place. Sites that
  changed a Mem's type by assigning `Flags` kept the buffer but lost `Static`/`Ephem`, so later text was
  copied into a shared short-text cache entry or a caller's bound `byte[]`.
- Reuse of cursor row caches and of the `BtCursor` itself was keyed by a connection counter that only moved
  for INSERT/UPDATE/DELETE text, not by what the storage could actually return.
- A returned `SatsaviStatement` still pointed at a program that had gone back to a pool.

## Decision
1. Every page buffer the page cache hands out is zeroed (`PCache.Fetch`).
2. Only `MemFlags.Dyn` grants write access to `Mem.Z`. A buffer without `Dyn` is borrowed (caller array,
   literal, cache entry, alias) and is never written or returned. `Mem.PrepareOwnedBuffer` is the single
   path to a writable span; `Mem.Release` drops `Z` for every type; type changes use releasing setters.
3. `Pager.ContentVersion` moves on every event that can change the bytes returned for any page (write,
   rollback, savepoint rollback, truncate, page move, cache clear, WAL invalidation, rollback-journal read
   lock). Cursor row caches and kept `BtCursor`s are reused only for the same `BTree` and an unchanged
   version.
4. A returned or disposed statement is detached (`Vdbe.Detached`) and every accessor throws
   `ObjectDisposedException`. Per-execution operator state is released on start, reset and failure, and an
   exception resets the program, as SQLite auto-resets a statement stepped after an error.

## Consequences
- Bound text and spans copied into a Mem that held a borrowed buffer now rent a pool buffer instead of
  writing through. Every `ApiAllocationBaselineTests` measurement is unchanged against the base commit
  (same test assembly, base `src` versus this change).
- Rollback-journal databases lose cross-execution cursor cache reuse (the pager re-reads every page per
  transaction there anyway); WAL and in-memory databases keep it while the data is unchanged.
- `SatsaviConnection.DataChangeVersion` is no longer read by the executor (PLAN W1.5 cleanup candidate).
- Details and tests: `docs/modules/execution/memory-and-records.md`, `cursors.md`,
  `statement-lifecycle-and-pooling.md`, `docs/modules/storage/pager-and-cache.md`.
