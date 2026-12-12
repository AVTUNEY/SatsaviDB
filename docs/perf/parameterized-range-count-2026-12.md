# Parameterized range count (W5.32), 2026-12-12

Query (`ScaleQualification.MeasureSecondaryRanges`):
`SELECT COUNT(*) FROM scale_rows WHERE category = ?1 AND amount >= ?2 AND amount < ?3`,
index `idx_scale_category_amount(category, amount)`, 256 executions per run.

Command: `dotnet run --project benchmarks/SatsaviDB.Benchmarks -c Release -- --scale --rows 100000`
(macOS arm64, three runs each, same build except `PhysicalPlanCompiler.FilteredAggregateEmitter.cs`).

| Build | ops/s (3 runs) | p50 ms | p99 ms |
| --- | --- | --- | --- |
| Before (index range + per-row WHERE re-check) | 11,946 / 11,994 / 11,918 | 0.026-0.027 | 0.196-0.197 |
| After (`IndexCountRange` for parameter bounds) | 18,538 / 18,716 / 18,804 | 0.014-0.016 | 0.185-0.191 |

Correctness conditions for the restored path are in
[../modules/planning/aggregation.md](../modules/planning/aggregation.md) (invariants);
`Sql/ParameterizedRangeCountDifferentialTests.cs` compares it with SQLite and with the
general path for NULL, text, real and extreme bounds.
