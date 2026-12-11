# SQLite compatibility

SQLite is the reference for SQL-visible behavior (`docs/CODING.md` §5). This file lists where SatsaviDB
intentionally or currently differs. Every entry names the test that pins it. Intentional differences need
human approval.

## Intentional differences

| ID | Behavior | SatsaviDB | SQLite | Pinned by | Approved |
|---|---|---|---|---|---|
| C1 | File format | Own header `SatsaviDB v1.0`, schema format 4, catalog table `satsavi_master`, stats table `satsavi_stat1` | `SQLite format 3`, `sqlite_master`, `sqlite_stat1` | `FileFormatCompatibilityTests` | yes (`docs/file-format-policy.md`) |

## Known gaps (not yet supported or not yet matching)

Populated from the module docs' "Known issues and risks" sections; triage into `docs/PLAN.md` W4.

| ID | Behavior | Current state | Evidence |
|---|---|---|---|
| G1 | Named parameters | Bound by insertion order, not name; repeated name binds NULL on second use | PLAN W1.7, `docs/modules/api.md` |
| G2 | Multi-argument `max(a,b,…)` / `min(a,b,…)` | Returns NULL (aggregate overrides scalar) | PLAN W1.11 |
| G3 | Unknown function / wrong arity | Unknown returns NULL; arity unchecked; `upper()` throws `IndexOutOfRangeException` | PLAN W1.11 |
| G5 | Triggers, ALTER TABLE, views, FTS after reopen | Lost or not loaded | PLAN W0.2 |
| G6 | Partial / expression indexes | Wrong rows | PLAN W0.3 |
| G7 | Explicit NULL into column with DEFAULT | Reads back the default | PLAN W0.4 |
| G8 | Unknown column | Silently column 0 instead of "no such column" | PLAN W1b.1 |
| G9 | `USING` / `NATURAL` joins | Cross product | PLAN W1b.2 |
| G10 | FK `ON DELETE/UPDATE` actions | Parse error | PLAN W1b.4 |
| G11 | `CREATE TABLE … AS SELECT` | Ignores aggregates/DISTINCT/ORDER BY/LIMIT | PLAN W1b.5 |
| G12 | Parser strictness (trailing tokens, `VACUUM INTO`, `END TRANSACTION`, big integers, BETWEEN with expressions) | Various | PLAN W1b.6 |
| G13 | FTS `NOT`, `CASE NULL WHEN NULL` | Wrong results | PLAN W1b.7 |
| G14 | Negative / ≥ 2^56 rowids | Corrupted on round-trip | PLAN W0.5 |
| G15 | `PRAGMA journal_mode=delete` from WAL | Re-enters WAL | PLAN W0.6 |
| G16 | GROUP BY without aggregates, IN-list duplicates, NULLs in index ranges, collation in index seeks, RIGHT JOIN, window partitions, DISTINCT+OFFSET | Wrong rows | PLAN W1d |
| G17 | Identifier case | Folded to lower case (result column names, messages) | PLAN W1b.8 |
| G18 | `TEMP` tables | Persisted in the main catalog; shadowing a main table is rejected | PLAN W0.7 |
