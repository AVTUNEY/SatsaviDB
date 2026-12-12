# ADR-0022. SQLite's rowid-alias rule for new tables, gated by schema format 6

Status: accepted (owner approved the format-gated approach)
Date: 2026-12-12

## Context
SQLite makes a column the rowid alias only when it is declared exactly `INTEGER PRIMARY KEY` on a rowid
table: not `INT`, `BIGINT`, `INT8`, `INTEGER(10)` or `UNSIGNED BIG INT`, not `INTEGER PRIMARY KEY DESC`;
a single-column `PRIMARY KEY(a)` table constraint on an `INTEGER` column is an alias (also with `DESC`).
Builds before this decision used a different rule: the first column-level `PRIMARY KEY` whose type starts
with `INT` (any length suffix ignored, `DESC` ignored, WITHOUT ROWID included), and never a table
constraint. PLAN W5.43/W5.46 ask for SQLite's rule.

Switching the rule in place would misread existing files: an `INT PRIMARY KEY` table written by an older
build stores the key as the rowid (`SELECT a` reads the rowid), and the same `CREATE TABLE` text read with
SQLite's rule takes `a` from the record and enforces it with a separate unique key. Nothing in the
catalog text says which rule a table was created under. In the other direction, an older build opening a
table written under SQLite's rule reads `a` from the rowid and returns wrong values without an error.

UPDATE of the alias did not move the row in older builds, so existing records may disagree with their
rowid; that defect is fixed separately (update.md) and records which still disagree are reported by
`PRAGMA integrity_check`.

## Decision
1. **Per-table marker.** A table whose alias column differs between the two rules
   (`SchemaObjectFactory.RowidRuleForNewTable`: the alias under the old rule is not the alias under
   SQLite's rule) gets a catalog row `('satsavi_rowid_rule', <table>, <table>, 0, 'INTEGER PRIMARY KEY')`
   (`CatalogWriter.InsertRowidRuleRow`), written in the same transaction as its `table` row. A table without
   a marker row uses the old rule. Tables whose rules agree (for example `INTEGER PRIMARY KEY`, `TEXT
   PRIMARY KEY`, `BIGINT PRIMARY KEY`, no key) get no row, so their files and bytes do not change.
2. **Schema format 6.** `FileFormatVersion.IntegerPrimaryKeyRowidRule = 6 = Current`;
   `SatsaviFileFormat.CurrentSchemaFormat` becomes 6 (manifest and API fingerprint updated). Inserting a
   marker row raises the header schema format to 6 in the same write transaction (`EmitMinimumFileFormat`,
   as ADR-0016); it is never lowered. Builds whose `Current` is 4 or 5 refuse such files (`Corrupt` on open,
   `NotADb` in `Inspect`) instead of ignoring the unknown row type and misreading the table.
3. **One flag decides.** `ColumnInfo.IsRowidAlias` is set once when the table is built
   (`SchemaObjectFactory.CreateTable` with `TableInfo.RowidRule`; `MarkLegacyRowidAlias` for the load fast
   path; R-tree id and FTS content id columns set it directly). `QueryPlanningHelpers.IsIntegerPrimaryKey`
   and `SchemaObjectFactory.RowidAliasColumn` read only the flag, so the planner, binder, INSERT, UPDATE,
   foreign keys and AUTOINCREMENT validation follow the table's rule without knowing it.
4. **Lifetime of the marker.** `SatsaviConnection.LoadSchema` reads marker rows before the table rows.
   ALTER TABLE rebuilds keep the table's rule; RENAME TO renames the marker row; DROP TABLE deletes it.
5. **Schemas and scope limits.** The marker row lives in the catalog of the table's own database (main,
   an attached file or TEMP, `CatalogWriter.InsertRowidRuleRow(..., schema)`), and the format bump goes to
   that database's header (ADR-0021 routing), so every schema follows SQLite's rule for new tables and an
   attached file carries its own marker when it is opened alone. Each schema load reads its own markers.
   WITHOUT ROWID tables keep the old rule under both (they are stored as rowid tables, schema.md).

Policy check (`docs/file-format-policy.md`): no byte of formats 4/5 is reinterpreted (format 6 is format 5
plus one catalog row kind); every table in an existing file keeps its interpretation; page, record, WAL and
journal layouts and read/write versions are unchanged; no fixture is modified, and the v1.0 fixture opens,
backs up and restores unchanged (`FileFormatCompatibilityTests`, `RowidAliasRuleTests`). The next release
fixture should contain a marker table so format 6 is pinned.

## Consequences
- New `INT PRIMARY KEY` (and the other differing declarations) behave as in SQLite: the key is an ordinary
  column with a unique in-memory autoindex rebuilt on open (schema.md), `rowid` is separate, text keys are
  accepted, `AUTOINCREMENT` on them fails with SQLite's error. `INTEGER` `PRIMARY KEY(a)` is an alias.
- Files with such tables need this build or newer. Files that only contain tables on which the rules
  agree keep format 4 or 5.
- `SELECT * FROM satsavi_master` shows the marker rows (SQLite has no such row kind).
- Old-rule tables in a file keep the old rule forever; there is no in-place migration. Copy-based
  migration (`CREATE TABLE new ...; INSERT INTO new SELECT ...`) gives a table SQLite's rule.
- Tests: `RowidAliasRuleDifferentialTests` (declarations against SQLite), `RowidAliasRuleTests` (format,
  marker lifetime, reopen, legacy tables next to new ones, fixture copy), `SchemaFormatUpgradeTests`.
