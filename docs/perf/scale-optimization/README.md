# Scale optimization execution plan (index)

Created 2026-07-17; status line in part 01 reads "Executed; final qualification
passed". Previously `docs/scale-optimization-execution-plan.md`. The content is
split verbatim at existing headings; read the parts in order.

| Part | Sections |
| --- | --- |
| [01-purpose-baseline-and-gates.md](01-purpose-baseline-and-gates.md) | Purpose; correctness priority; status values; measured baseline; execution summary (accepted changes and reusable qualification commands); program gates |
| [02-work-packages-opt-00-to-05.md](02-work-packages-opt-00-to-05.md) | Ranked work packages OPT-00 (benchmark observability) to OPT-05 (B-tree and indexed-write I/O amplification) |
| [03-work-packages-opt-06-to-10.md](03-work-packages-opt-06-to-10.md) | OPT-06 (secondary-index range aggregation) to OPT-10 (cold-open and schema loading) |
| [04-execution-and-qualification.md](04-execution-and-qualification.md) | Protected paths; deferred or approval-required work; benchmark matrix; recommended execution order; per-change execution worksheet template; final qualification checklist |

## Notes for readers

- Evidence files it cites live under `perf-results/scale/`, which is ignored by
  git (`.gitignore` entry `/perf-results/`), so they are not in the repository.
- Part 01 cites `docs/performance-audit-2026-07-17.md` as a related audit. That
  file is not in the repository.
- The qualification commands it uses are documented in
  [../../qualification/soak-and-scale.md](../../qualification/soak-and-scale.md).
