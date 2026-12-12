# ADR-0022. `INT PRIMARY KEY` stays a rowid alias until a per-table marker exists

Status: proposed (blocked: needs owner approval of a file-format change)
Date: 2026-12-12

## Context
SQLite makes a column the rowid alias only when it is declared exactly `INTEGER PRIMARY KEY` on a rowid
table: not `INT`, `BIGINT` or `UNSIGNED BIG INT`, not `INTEGER PRIMARY KEY DESC`, and not a
`PRIMARY KEY(a)` table constraint unless the type is `INTEGER`. SatsaviDB treats every column-level
`PRIMARY KEY` whose type starts with `INT` as the alias (`QueryPlanningHelpers.IsIntegerPrimaryKey`,
about 45 call sites in `Compiler/Planning`, the binder and `SchemaObjectFactory.RowidAliasColumn`), and
never treats a `PRIMARY KEY(a)` table constraint as one. PLAN W5.43 asks for SQLite's rule.

Evidence gathered on this build (`a INT PRIMARY KEY, b`, rows dumped from the table b-tree):

| Statement | Rowid | Record value of `a` | `SELECT a` today |
|---|---|---|---|
| `INSERT VALUES(1, ...)` / `VALUES(NULL, ...)` | 1 / 2 | 1 / 2 | 1 / 2 |
| `UPDATE d SET a = 10 WHERE rowid = 2` | 2 | 10 | 2 |
| `UPDATE d SET rowid = 50 WHERE rowid = 1` | 1 | 50 | 1 |

INSERT copies the final rowid into the record, but UPDATE writes the new key into the record and keeps the
old rowid (UPDATE never moves a row; the same happens for `INTEGER PRIMARY KEY`). Reads take the value
from the rowid. Existing files therefore contain alias-column records that disagree with the rowid, and
the rowid is the value users see today.

Consequences of switching the rule in place:
1. Reading existing tables with SQLite's rule would take `a` from the record and change visible values
   (10 instead of 2 above), and `WHERE a = 2` would stop finding the row. That misreads existing files.
2. A table written under the new rule stores rows whose rowid is not the key. An older build opening the
   file reads `a` from the rowid and returns wrong values without an error.
3. The `CREATE TABLE` text in `satsavi_master` is the same before and after, so nothing in a file says
   which rule a table was created under.

## Decision (proposed)
Keep the current rule for every table this build reads, and change it only for tables that carry an
explicit marker, introduced with a schema format bump in the style of ADR-0016:

- Schema format 6: the format is raised in the transaction that creates the first table whose
  declared key would be read differently under SQLite's rule (`INT`/`BIGINT`/... `PRIMARY KEY`,
  `INTEGER PRIMARY KEY DESC`, `INTEGER` `PRIMARY KEY(a)` constraints). Older builds then refuse the file
  instead of misreading it.
- A per-table marker so tables created before the bump keep the old rule. Options: a reserved catalog
  row (`type = 'satsavi_rowid_rule'`), or a flag column in a format-6 catalog. Owner choice.
- `ColumnInfo.IsRowidAlias` is computed once in `SchemaObjectFactory.CreateTable` from the marker and
  the declaration, and `QueryPlanningHelpers.IsIntegerPrimaryKey` (Planning) reads it instead of the
  type prefix.
- Separately and first, UPDATE must move a row when its rowid alias changes (delete and re-insert with
  conflict checks), so new records never disagree with their rowid. Until then a tool such as
  `integrity_check` could report alias records that differ from the rowid, but it must not repair them.

## Consequences
- Until approval nothing changes: `INT PRIMARY KEY` remains an alias, recorded in
  `docs/modules/compiler/insert.md` (known issues) and PLAN W5.43.
- The change touches the planner (owned by another work stream), the file header and the catalog, so it
  needs the approval listed in `CLAUDE.md` before implementation.
- The UPDATE-does-not-move-rowid defect is a data-integrity bug on its own and should be scheduled
  independently of this ADR.
