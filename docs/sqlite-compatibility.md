# SQLite compatibility

SQLite is the reference for SQL-visible behavior (`docs/CODING.md` §5). This file lists where SatsaviDB
intentionally or currently differs. Every entry names the test that pins it. Intentional differences need
human approval.

## Intentional differences

| ID | Behavior | SatsaviDB | SQLite | Pinned by | Approved |
|---|---|---|---|---|---|
| C1 | File format | Own header `SatsaviDB v1.0`, schema format 4, or 5 once trigger/virtual-table rows exist (ADR-0016), catalog table `satsavi_master`, stats table `satsavi_stat1` | `SQLite format 3`, `sqlite_master`, `sqlite_stat1` | `FileFormatCompatibilityTests` | yes (`docs/file-format-policy.md`) |

## Known gaps (not yet supported or not yet matching)

Populated from the module docs' "Known issues and risks" sections; triage into `docs/PLAN.md` W4.

| ID | Behavior | Current state | Evidence |
|---|---|---|---|
| G17 | Identifier case | Folded to lower case (result column names, messages) | PLAN W1b.8 |
| G18 | `TEMP` / `TEMPORARY` objects | Rejected with an explicit error (not implemented) | PLAN W0.7 |
| G19 | `VACUUM INTO` | Rejected with an explicit error | front-end review |
| G20 | FTS `-term` | Excludes the term (FTS3/4 style); FTS5 reads `-` as a column filter | front-end review |
| G21 | `INDEXED BY name` | Accepted; the index name is not checked | front-end review |
| G23 | RIGHT JOIN after another join; mixed window specs in one SELECT | Rejected with an explicit error | PLAN W1d.7, W1d.8 |
| G24 | LEFT JOIN chains, 12 vs 12.0 in DISTINCT/GROUP BY, integer overflow in `+`, collation in IN/DISTINCT/UNIQUE NOCASE | Wrong results | PLAN W5.28, W5.29, W5.31 |
| G25 | `INT PRIMARY KEY` | Treated as a rowid alias (SQLite: only `INTEGER PRIMARY KEY`) | PLAN W5.43 |
| G26 | AUTOINCREMENT on attached databases | Rejected | ADR-0019 |
| G27 | ATTACH | Unsafe (no commit for attached files, lost indexes/triggers) | PLAN W5.40 |
