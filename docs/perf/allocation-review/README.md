# Runtime allocation review (index)

Dated 2026-07-16. Previously `docs/allocation-review.md`. The content is split
verbatim at existing headings; read the parts in order.

| Part | Sections |
| --- | --- |
| [01-accepted-findings.md](01-accepted-findings.md) | Scope and constraints; accepted finding 1 (concatenation temporary ownership); accepted finding 2 (UTF-8 conversion cache nodes and collision safety), each with finding, behavior, change, correctness analysis, trade-offs, and benchmark |
| [02-hot-paths-and-prioritized-report.md](02-hot-paths-and-prioritized-report.md) | Reviewed hot paths where allocations should remain (record codec, page cache and B-tree, pager/WAL/recovery, transactions and locks, result materialization, JSON/FTS/table functions); prioritized report (sections 1 to 7); reproduction commands |

## Notes for readers

- This is a historical record. It was not rewritten when the repository moved to
  the `src/`, `tests/`, `tools/`, `benchmarks/` layout.
- The reproduction commands in part 02 use `SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj`.
  The project now lives at `benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj`.
- The benchmarks it names are in `benchmarks/SatsaviDB.Benchmarks/Microbenchmarks`
  (`ConcatBenchmarks`, `Utf8ConversionCacheBenchmarks`). See
  [../../modules/benchmarks.md](../../modules/benchmarks.md).
