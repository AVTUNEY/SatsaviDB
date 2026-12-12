# ADR-0023. Collated and exact index key order (schema format 7)

Status: accepted (owner approved the design; implemented)
Date: 2026-12-12

## Context
Persistent index b-trees were ordered by `PersistentIndexStore.CompareRecords`, which compared fields with
`IndexInfo.CompareMemVal`. Two parts of that order differ from SQLite:

1. **Text was always BINARY.** An index on a `COLLATE NOCASE`/`RTRIM` column, or with an explicit `COLLATE` in
   `CREATE INDEX`, was stored in byte order. To stay correct the schema loader turned such columns into
   expression columns (`IndexInfo.TryAddIndexedColumn`), so no planner used them, and a `UNIQUE` index on a
   NOCASE column enforced case-sensitive uniqueness. SQLite orders these indexes by the collation (PLAN W5.31, W5.44).
2. **Numbers were compared as doubles** (`IndexInfo.CompareNumeric`). An INTEGER and a REAL that are equal as
   doubles but not exactly (`9007199254740993` vs `9007199254740992.0`, values near 2^63) tie and are ordered by
   rowid. SQLite compares them exactly (`sqlite3IntFloatCompare`). Index seeks with literals of magnitude 2^53
   or more were avoided (`QueryPlanningHelpers.IsInexactIndexKey`); parameters, DISTINCT skip-scans and index
   order could still differ.

Both fixes change which byte sequence sorts first in an existing index b-tree. An index written with the old
order and searched with the new comparator can hide entries, so this changes the interpretation of existing
bytes (`docs/file-format-policy.md`). Schema format 6 is taken by the rowid-alias rule (ADR-0022), so the new
order is format 7.

Options considered:
1. **Per-index marker in the catalog.** Older builds would ignore it and keep writing old-order entries into
   new-order indexes. Rejected.
2. **Schema format 7** (header offset 44): "every index of this file uses key order 2". Builds whose
   `FileFormatVersion.Current` is below 7 refuse the file (`Corrupt` on open, `NotADb` in `Inspect`).
3. **Always rebuild on open.** Writes on every open, also read-only opens. Rejected.

## Decision
Option 2, with an explicit, transactional upgrade:

- `FileFormatVersion.CollatedIndexOrder = 7 = Current`. New files start at format 4 (ADR-0016 unchanged).
  `IndexKeyOrders.ForSchemaFormat` maps 1-6 to `IndexKeyOrder.Legacy` and 7 to `IndexKeyOrder.Collated`.
- The schema loader reads meta index 2 of each database file (`BTree.ReadSchemaFormat`,
  `SatsaviConnection.ReadIndexKeyOrder`) and stores the order per schema (`DatabaseSchema.IndexKeyOrderOf`).
  Every `IndexInfo` of that file gets it (`IndexInfo.UseKeyOrder`) before its columns are added. Attached and
  TEMP databases use their own header.
- `IndexInfo.KeyCollations[i]` holds the canonical collation of each key column (explicit `COLLATE` in the
  index, else the column's declared collation; `null` is BINARY). With `Collated` order, `CompareKeyField`
  compares text with that collation and numbers with `VdbeMem.CompareNumbers` (exact). `Legacy` keeps
  `CompareMemVal` bit for bit. `CompareRecords`, `CompareCurrentPrefix*`, `ComparePrefix`, `HasPrefixConflict`,
  the in-memory `Entries` search, `KeyInfoCache` comparers and UNIQUE checks all go through it.
- **Upgrade triggers** (the first statement that needs order 2 on a file below format 7):
  `CREATE INDEX`/`CREATE UNIQUE INDEX` with a non-BINARY key column, `CREATE TABLE` with a non-BINARY
  `UNIQUE`/`PRIMARY KEY` column, a full `REINDEX` (main and attached files), and `VACUUM` (main file).
  `REINDEX` and `VACUUM` raise nothing on a file without indexes. Ordinary writes, `REINDEX <name>` and plain
  `CREATE INDEX` keep the legacy order, so an old file is rewritten only when a statement asks for it.
- **Upgrade transaction** (`IndexKeyOrderUpgrade.Emit`, opcode `UpgradeIndexKeyOrder`), inside the statement's
  write transaction, journal/WAL protected: (a) the opcode reads the header; at format 7 it skips the block;
  otherwise it switches every `IndexInfo` of the file to `Collated` in place (`AdoptCollatedKeyOrder`),
  re-sorts in-memory indexes and fails with `UNIQUE constraint failed` on collation-equal keys; (b) every
  persistent index is rebuilt with the REINDEX machinery (`MetadataCompiler.EmitIndexRebuild`: `Clear` keeps
  the root page, entries are re-inserted from the table under the new comparator, so a UNIQUE collision fails
  the same way); (c) format 7 is written to page 1 (`EmitMinimumFileFormat`) and the schema cookie is bumped;
  (d) the statement continues. Root pages and catalog rows do not change.
- A failure or rollback undoes pages and header together; the statement is schema-changing
  (`Vdbe.ChangesSchema`, also for `REINDEX` and `VACUUM`), so the connection reloads the legacy schema. Other
  connections reload through the cookie bump and read format 7.
- **Planner rule.** A key column is a plain column only when its collation equals the declared collation of the
  table column and is either BINARY or the file uses `Collated` order; otherwise it stays an expression column.
  Seeks, ranges, IN lists, ORDER BY and the DISTINCT skip-scan may use a collated plain column (comparisons
  without explicit `COLLATE` use the declared collation, SQLite's rule); any explicit `COLLATE` on a query
  operand or ORDER BY term disables index use. Planner paths that were not audited for collation skip every
  index with `IndexInfo.HasCollatedKeyColumns`. With `Collated` order, literals and IN values of magnitude 2^53
  or more are index keys again (`CollectExactKeyTerms`, tier-1 `exactKeys`).
- `PRAGMA integrity_check` walks each persistent index and reports the first entry out of order under the
  file's comparator (`PersistentIndexStore.FindOutOfOrderEntry`).

Policy check: no byte of formats 4-6 is reinterpreted; the new interpretation is gated by a header version
older builds refuse; migration is explicit and transactional; recovery, backup and restore are byte copies.
A release fixture with a format-7 file (collated UNIQUE index, mixed integer/real keys near 2^53) must be added
before the next release.

## Consequences
- UNIQUE NOCASE/RTRIM is enforced by the collation and collated indexes serve collated queries once a file is
  at format 7. Files never upgraded keep their behavior, including the documented differences for large keys.
- An older build cannot open a format-7 file. Downgrade is an offline copy (`docs/file-format-policy.md`).
- The first upgrade rebuilds every index of the file once; cost is proportional to the index data and journaled.
- Tests: `CollatedIndexOrderDifferentialTests` (SQLite differential, with and without indexes),
  `IndexKeyOrderUpgradeTests` (legacy files, triggers, rollback, UNIQUE collisions, attached/TEMP, fixture,
  integrity), `IndexKeyOrderUpgradeCrashTests` (rollback-journal and WAL crash points, in the durability gate).
