# ADR-0023. Collated and exact index key order (schema format 6)

Status: proposed (owner approved the goal; the design below needs review before code)
Date: 2026-12-12

## Context
Persistent index b-trees are ordered by `PersistentIndexStore.CompareRecords`, which compares fields with
`IndexInfo.CompareMemVal`. Two parts of that order differ from SQLite:

1. **Text is always BINARY.** An index on a `COLLATE NOCASE`/`RTRIM` column, or with an explicit `COLLATE` in
   `CREATE INDEX`, is stored in byte order. To stay correct the schema loader turns such columns into
   expression columns (`IndexInfo.TryAddIndexedColumn`), so no planner uses them for seeks, ranges, ordering
   or grouping, and a `UNIQUE` index on a NOCASE column enforces case-sensitive uniqueness
   (`HasPrefixConflict` compares binary). SQLite orders these indexes by the collation (PLAN W5.31, W5.44).
2. **Numbers are compared as doubles** (`IndexInfo.CompareNumeric`). An INTEGER and a REAL that are equal as
   doubles but not exactly (`9007199254740993` vs `9007199254740992.0`, values near 2^63) tie and are
   ordered by rowid. SQLite compares them exactly (`sqlite3IntFloatCompare`). Since W5.44 every runtime
   comparison is exact (`VdbeMem.CompareIntegerToReal`); index seeks with literals of magnitude 2^53 or more
   are avoided (`QueryPlanningHelpers.IsInexactIndexKey`), but parameters, DISTINCT skip-scans, streaming
   GROUP BY and index order can still differ for such values.

Both fixes change which byte sequence sorts first in an existing index b-tree. An index written with the old
order and searched with the new comparator can hide entries (a lower-bound seek lands inside a run that is not
sorted by the search comparator), so this is a change in the interpretation of existing bytes
(`docs/file-format-policy.md`: "requires a new read/write version" or an equivalent gate).

Options considered:
1. **Per-index marker in the catalog** (new hidden table or extra catalog field naming the order version of
   each index). Older builds would ignore the marker and keep writing old-order entries into new-order
   indexes, corrupting them silently. Rejected unless combined with option 2.
2. **Schema format 6** (header offset 44, as ADR-0016 did for format 5): format 6 means "every index in this
   file uses key order 2 (collated text, exact numbers)". Builds whose `FileFormatVersion.Current` is 5 refuse
   the file (`Corrupt` on open, `NotADb` in `Inspect`), so no old build can misread or extend a new-order
   index. Files at format 4/5 keep order 1 and stay readable by older builds.
3. **Always rebuild on open.** Writes on every open of an old file, also read-only opens; rejected.

## Decision (proposed)
Option 2, with an explicit upgrade, never a silent reinterpretation:

- `FileFormatVersion.Current = 6` (`CollatedIndexOrder`). New files start at format 4 (ADR-0016 unchanged).
- `IndexInfo.KeyOrder` (1 or 2) is set from the header at schema load (all indexes of one database file share
  it; attached databases use their own header). `CompareMemVal`, `CompareRecords`, `ComparePrefix`,
  `HasPrefixConflict`, the in-memory `Entries` search and `KeyInfoCache` choose the comparator from it.
  Order 1 is today's comparator, kept bit for bit for formats 4 and 5.
- **Upgrade to 6** happens in the first write transaction that needs order 2, in this order and inside that
  transaction (journal/WAL protected, undone by rollback): (a) rebuild every index of the file with the order-2
  comparator into fresh b-trees (`REINDEX` machinery, `MetadataCompiler.EmitIndexRebuild`, old roots freed),
  (b) write format 6 to page 1, (c) continue with the statement. Triggers for the upgrade: `CREATE INDEX` or
  `CREATE UNIQUE INDEX` with a non-BINARY column or `COLLATE`, a full `REINDEX`, and `VACUUM`. Other writes keep
  order 1, so an old file is only rewritten when the user asks for a collated index or a rebuild.
  A `UNIQUE` collated index whose existing rows collide under the collation fails the upgrade with
  `UNIQUE constraint failed` and leaves the file at its old format (the whole transaction rolls back).
- After commit the connection reloads the schema (`IndexInfo` objects are recreated, so no cached `KeyInfo`
  carries the old order); after rollback it keeps the order-1 schema. Other connections see the new schema
  through the schema cookie bump that the rebuild performs.
- With order 2, `TryAddIndexedColumn` keeps collated columns as plain columns with an `IndexInfo.Collations`
  entry; planners may use such a column for a seek, range, ORDER BY, GROUP BY or DISTINCT only when the
  comparison or ordering collation equals the index column collation (SQLite's rule), and keep declining
  otherwise. With order 1 nothing changes.
- `PRAGMA integrity_check` verifies key order with the comparator of the file's order (order 2 checks collated
  and exact order), so a mis-ordered index is reported, not trusted.

Policy check (`docs/file-format-policy.md`): no byte of formats 4/5 is reinterpreted (order 1 is kept for
them); the new interpretation is gated by a header version older builds refuse; migration is explicit and
transactional; recovery, backup and restore are byte copies and need no change; a release fixture with a
format-6 file (collated UNIQUE index, mixed integer/real keys near 2^53) must be added before release.

## Consequences
- UNIQUE NOCASE is enforced case-insensitively and collated indexes serve collated queries once a file is at
  format 6. Files never upgraded keep the current behavior, including the documented differences.
- An older build cannot open a format-6 file. Downgrade is an offline copy (`docs/file-format-policy.md`).
- The first collated `CREATE INDEX` or `REINDEX` on a large old file rebuilds every index once; cost is
  proportional to the index data and is journaled.
- Work items: comparator split and `KeyOrder` (Storage/Indexes, Compiler/Schema); upgrade transaction
  (Compiler/Statements, Storage/BTree); planner collation matching (Planning/AccessPaths, Sorting,
  Aggregation); integrity check; durability gate with crash injection during the upgrade; fixture.
- Not implemented yet: the items in PLAN W5.44 that depend on this ADR stay open until it is accepted.
