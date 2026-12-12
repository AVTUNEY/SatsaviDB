# Sorting

**Purpose.** Implements ORDER BY (and other sorted materialisations) with an in-memory row buffer, an optional top-K heap for `ORDER BY ... LIMIT k`, and an external merge sort that spills sorted runs to temporary files.
**Folder / namespace.** `Execution/Sorting/*` (`VdbeExecutor.SorterOps.cs`, `TopKHeap`, `SorterSpillState`, `PresortedInputDetector`), `SorterState` in `Execution/Core/VdbeTypes.cs`. Namespace `SatsaviDB.Execution`.
**Depends on / used by.** `Infrastructure.Common.SorterComparer`, `SortComparisonBufferPool`, `GlobalConfig.Instance.ExternalSortThreshold` (default 4 MiB), `ExecutionMemoryBudget`, `Diagnostics.BenchmarkDiagnostics`. Compiler supplies `Vdbe.SortMetadata` (per cursor: `UseExternalSort`, `Limit`).

## Opcodes
| Opcode | Handler | Effect |
|---|---|---|
| `SorterOpen` | `ExecuteSorterOpen` | New `SorterState` on cursor `P1` (`ECurType = Sorter`); `P2` = ORDER BY key count; `P4.Ai` descending flags; `P4.P` collations; reads `SortMetadata` |
| `SorterInsert` | `ExecuteSorterInsert` | Adds registers `P2..P2+P3-1` as one row, or offers it to the top-K heap |
| `SorterCheck`, `SorterCheckColumnProduct` | `ShouldJumpSorterCheck`, `ShouldJumpSorterColumnProduct` | Skip rows that cannot enter the top-K heap |
| `SorterSort` | `ExecuteSorterSort` | `CompleteSort`, or extract the heap into `SortedIdx` |
| `SorterNext` | `ExecuteSorterNext` | `ReadIdx++` |
| `SorterData` | `ExecuteSorterData` | Copies data columns (after the `NOrderBy` keys) to registers or straight into `PResultRow` when the next op is a matching `ResultRow` |
| `SorterKeys`, `SorterRow`, `SorterCompare` | helpers in `SorterOps` | Key copy, random access by sorted index, compare |
| `Sort` (inline in `ExecuteLoop`) | `Array.Sort` over `SortedIdx` | Does not consult spill state. The compiler only references `Opcode.Sort` in `PhysicalSelectCompiler.Compiler.Explain.cs` (verified by search) |

## SorterState
- Rows are stored flat in `Buf` (`Mem[]`, stride = columns per row) with `SortedIdx` (`int[]`) holding the permutation. `RowCount`, `Stride`, `NOrderBy`, `Desc`, `Collations`, `ReadIdx`.
- `AddRow` reserves `EstimateRowBytes` (64 bytes per column plus payload) against the connection's `ExecutionMemoryBudget`, then copies each column with `SorterCloneOrAliasInto`: a deep copy into a buffer from the static `s_bytePool`, or, when two source columns share the same `Z`, an alias of the earlier destination column without `Dyn` (so each payload is returned once).
- When `ExternalSortLimit` is null and the estimated in-memory bytes reach `ExternalSortThreshold`, `SpillCurrentRun` sorts the current buffer, writes it as a run, and releases the in-memory rows.
- `CompleteSort` sorts in memory, or (if any run was spilled) spills the remainder and calls `SorterSpillState.CompleteMerge`.
- `Reset` (called from `ExecutionFrame.ResetProgram` when `HasSorterCursors`) releases rows / spill and the heap. `ReleaseBuffers` (called from `VdbeCursor.ReleaseSorter`) additionally returns `Buf`, `SortedIdx` and pooled `Desc`.
- Rows with equal keys keep insertion order: `SorterComparer` falls back to the row index and `SpillRunComparer` to the run ordinal.
- `Row(idx)` returns `Buf` span, or `SorterSpillState.ReadRow` after a merge.

## Top-K heap
`TopKHeap` keeps `k` row indexes (`ArrayPool<int>.Shared`) ordered by the sorter comparer, with a fast path for a single key without collation. It is created lazily when `UseExternalSort && ExternalSortLimit.HasValue` (`ExecuteSorterInsert`, `ShouldJumpSorterCheck`). `SorterSort` extracts it into `SortedIdx`.

## External sort (spill)
- `SorterSpillState.CreateTemporaryStream` creates `Path.GetTempPath()/satsavidb-sort-{Guid:N}.tmp` with `FileOptions.DeleteOnClose`, `FileMode.CreateNew`, `FileShare.Read | Delete`. Names are random per run, so concurrent connections never share a file.
- Run format per `Mem`: 28-byte header (flags without ownership bits, `Enc`, `ESubtype`, `NZero`, `I`, `R` bits, payload length) then payload bytes (`WriteMem` / `ReadMem`).
- Merge: k-way via `PriorityQueue<SpillRun, SpillRun>` with `SpillRunComparer`. If the program uses `SorterRow` or `WindowRow` on the cursor (detected by scanning `AOp` in `ExecuteSorterOpen`), the merge is materialised into one random-access temp file with a row-offset index; otherwise it streams and rows must be read in ascending order (`ReadStreamingRow` throws otherwise).
- After a merge, `ReadRow` decodes into a single reused `_loadedRow` array.

## Invariants
- Sorter payload buffers carry `Dyn` only on the owning copy; aliases created by `SorterCloneOrAliasInto` have no `Dyn`. `SorterCloneInto` sets `Dyn` on every deep copy it rents from `s_bytePool`, because sorter buffers use `Dyn` as their ownership bit, so every pooled payload is returned exactly once.
- Sorter memory is always released through `SorterState.Reset` / `ReleaseBuffers`, which return arrays to the static pools with `clearArray: false` after releasing each row Mem (`SorterReleaseMem` sets the Mem to `default`).
- `AttachMemoryBudget` throws if rows are still reserved.

## Process-wide state
| Field | Holds | Cleared | Crosses connections |
|---|---|---|---|
| `SorterState.s_memPool` (`ArrayPool<Mem>.Create`, max 131072 elements, 8 per bucket) | `Buf` arrays | Rows are reset to `default` before return; `ReturnMemArray` uses `clearArray: false` | Yes; slots beyond `RowCount * Stride` may still hold old values, but `EnsureCapacity` clears the tail of new arrays |
| `SorterState.s_intPool` | `SortedIdx` | not cleared | Yes; indexes only |
| `SorterState.s_bytePool` (max 256 KiB per array, 4096 per bucket) | Row payloads | not cleared | Yes; a returned payload may still be aliased by an `Ephem` register (see risks) |
| `SortComparisonBufferPool` (Infrastructure) | `Desc` bool arrays | | Yes |
| Temp files | spilled runs | `DeleteOnClose` | No (GUID names) |

## Tests
`tests/SatsaviDB.Tests/Execution/SorterAndWindowTests.cs`, `SortBufferPoolTests.cs`, `tests/SatsaviDB.Tests/Performance/SorterAndPatternPerformanceTests.cs`, `tests/SatsaviDB.Tests/Sql/ResourceLimitTests.cs` (memory budget), `CompoundSelectTests.cs`.

## How to change it
- New sort-related state belongs on `SorterState`; release it in both `Reset` and `ReleaseBuffers`.
- If a new op needs random access to sorted rows, make sure `ExecuteSorterOpen` detects it, otherwise a spilled sort streams and random reads throw.
- Keep `SorterReleaseMem` the only place that returns row payloads.

## Known issues and risks
1. `ExecuteSorterData` (non-result path), `ExecuteSorterKeys` and `ExecuteSorterRow` use the executor `Copy`, which aliases the sorter's payload (`Ephem`). After `SorterState.Reset`/`ReleaseBuffers`, or after the next spilled `ReadRow` reuses `_loadedRow`, those registers point at buffers owned by `s_bytePool` or the next row. Combined with the flag-overwrite write-through described in [memory-and-records.md](memory-and-records.md#known-issues-and-risks), this can write into a buffer another connection's sorter has rented. Unverified by repro.
2. `PresortedInputDetector` / `CursorOrderingInfo` have no callers outside their file (verified by search).
3. `ExecuteSorterOpen` allocates a new `SorterState` per open and scans `AOp` for `SorterRow`/`WindowRow` each time.
4. The inline `Opcode.Sort` handler ignores spilled runs (`RowCount == 0` after a spill makes it jump as if empty); safe only while the compiler never emits it for sorter cursors.
