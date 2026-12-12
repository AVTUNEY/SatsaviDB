# SQLite compatibility

SQLite is the reference for SQL-visible behavior (`docs/CODING.md` §5). This file lists where SatsaviDB
intentionally or currently differs. Every entry names the test that pins it. Intentional differences need
human approval.

## Intentional differences

| ID | Behavior | SatsaviDB | SQLite | Pinned by | Approved |
|---|---|---|---|---|---|
| C1 | File format | Own header `SatsaviDB v1.0`, schema format 4, raised to 5 for trigger/virtual-table rows (ADR-0016), 6 for rowid-rule markers (ADR-0022), 7 for collated/exact index order (ADR-0023), catalog table `satsavi_master`, stats table `satsavi_stat1` | `SQLite format 3`, `sqlite_master`, `sqlite_stat1` | `FileFormatCompatibilityTests` | yes (`docs/file-format-policy.md`) |
| C2 | `excluded.x` in an upsert | The value as it would be stored, converted to the column type, as SQLite documents | The value before conversion (8 into a TEXT column reads back as integer 8) | `IntentionalDifferenceTests` | yes (2026-12-13) |
| C3 | Ranking and highlighting of full-text queries with NOT, or OR with phrases, NEAR or column filters | Only phrases of sides that match the row count; the same rows are found | Also counts phrases of a side that did not match when its scan stands on the row | `IntentionalDifferenceTests` | yes (2026-12-13) |

## Known gaps (not yet supported or not yet matching)

Populated from the module docs' "Known issues and risks" sections; triage into `docs/PLAN.md` W4.

| ID | Behavior | Current state | Evidence |
|---|---|---|---|
| G19 | `VACUUM INTO` | Rejected with an explicit error | front-end review |
| G21 | `INDEXED BY name` | Accepted; the index name is not checked | front-end review |
| G23 | Outer joins whose columns cannot be traced (ambiguous names); window specs that cannot be split (`SplitWindowSpecs`) | Rejected with an explicit error | PLAN W1d.7, W1d.8 |
| G24 | Large-number and collated index order in format 4–6 files | Old (double/BINARY) order until the file is upgraded to format 7 | ADR-0023 |
| G25 | `INT PRIMARY KEY` | Treated as a rowid alias (SQLite: only `INTEGER PRIMARY KEY`) | PLAN W5.43 |
| G26 | AUTOINCREMENT, virtual tables, ANALYZE on attached/temp databases | Rejected or unsupported | ADR-0019, PLAN W5.55 |
| G28 | WAL, in-memory and journal-off attached files | Atomic per file only (as SQLite) | ADR-0020 |
