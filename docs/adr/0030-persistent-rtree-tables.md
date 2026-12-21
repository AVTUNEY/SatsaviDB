# ADR-0030. R-tree tables keep their definition and rows in the database file

Status: accepted (no format change; reusing schema format 5 should be confirmed before the first release)
Date: 2026-12-12

## Context
`CREATE VIRTUAL TABLE r USING rtree(id, x0, x1)` wrote nothing to the file. The definition lived in the
creating connection's `DatabaseSchema` and the rows in `RTreeIndex.Entries`, so close/reopen lost both
(`no such table: r`), a second connection never saw the table, and ROLLBACK, ROLLBACK TO and a failed
statement left the rows changed. SQLite stores R-tree content in shadow tables inside the same file.

FTS5 tables had the same defect and were fixed by ADR-0005: a catalog row for the definition, a regular
shadow table for the rows written in the same statement, and an in-memory index that is only a cache.

Options considered:
1. **Store SQLite's shadow tables** (`r_node`, `r_parent`, `r_rowid` with packed R-tree nodes). It needs
   the tree algorithms (choose leaf, split, condense) and a new on-disk node encoding. A real R-tree search
   structure is out of scope, and this file format is not read by SQLite anyway.
2. **Reuse the ADR-0005 mechanism**: one ordinary table per R-tree, cache in memory.
3. Serialize the whole index as one blob at commit. Rewrites everything per commit and needs its own
   savepoint and statement-rollback handling. Rejected.

## Decision
Option 2, with one mechanism for FTS5 and R-tree tables.

- CREATE VIRTUAL TABLE for `rtree` and `rtree_i32` writes `('table', r, r, 0, 'CREATE VIRTUAL TABLE ...')`
  and creates the content table `r_rowid(id INTEGER PRIMARY KEY, c0, ..., cN)`. The name is one of SQLite's
  three R-tree shadow names, so a script that creates `r_rowid` itself fails here as it does in SQLite
  (`table "r_rowid" already exists`). The columns differ from SQLite's `r_rowid`.
- Each content row is the exact record the statement inserted into the R-tree table, keyed by its id.
- `VdbeExecutor.WriteVirtualTableContent` writes or deletes the content row before the in-memory entry
  changes, inside the statement's transaction. Atomicity, savepoints, crash recovery, VACUUM, backup and
  integrity check are those of an ordinary table b-tree; nothing was added to the pager, WAL or journal.
- `RTreeIndex` is a cache. `TableInfo.ContentCacheStale` (formerly `FtsIndexStale`) is set on schema load,
  on every rollback, when another connection's commit is observed and when a content write fails;
  `SatsaviConnection.EnsureVirtualTableCurrent` rebuilds it when the table is next opened. Queries on an
  unchanged database never read the content table.
- A missing content table is an error (`Corrupt`) on read and write, also for FTS5, where rows used to be
  kept in memory only and were lost without a message.
- Schema format: no new number. The definition row is a `CREATE VIRTUAL TABLE` row, so `CatalogWriter`
  raises the header to schema format 5 in the same transaction (ADR-0016).

### Why format 5 is enough
Builds older than ADR-0016 reject format 5 (`Corrupt` on open, `NotADb` in `Inspect`). Builds between
ADR-0016 and this change accept formats 5 to 7 and know the module name `rtree`: they would load the row as
an empty in-memory table and keep new rows in memory. They do not damage stored rows, except that DROP TABLE
there leaves `r_rowid` behind. No such build was released or tagged (the first release is
`1.0.0-preview.1`), so a format number that only guards against them was not added. If one was distributed,
the remedy is a higher minimum format for R-tree rows in `CatalogWriter.InsertRow`; that needs approval.

### Statement semantics that durable rows made visible
With rows in the file, wrong DML is permanent data loss, so these were aligned with SQLite at the same time:
- INSERT of an existing id fails with `UNIQUE constraint failed: r.id` (code 19) and obeys OR
  IGNORE/REPLACE/FAIL/ROLLBACK; it used to overwrite the row, also for OR IGNORE.
- UPDATE of the id column moves the row; it used to be ignored.
- DELETE with an id range deletes the rows; it used to delete none. SELECT with an id range returned one
  NULL row.
- Negative integer coordinates keep their sign when a record is decoded.
- Scans return rows in id order, so a table gives the same order before and after reopen and the planner's
  "already in rowid order" rule holds; a scan on the inner side of a join restarts for every outer row.

## Consequences
- R-tree tables survive close/reopen and are visible to other connections in rollback and WAL modes
  (`RTreePersistenceTests`, `RTreeCrashRecoveryTests` in the durability gate, `RTreeDmlDifferentialTests`).
- Page, record, index, WAL, journal and header layouts are unchanged. No fixture is added because no release
  is cut; the next release fixture should contain an R-tree table.
- The whole table is in memory while it is used, as before, and the first use after open, rollback or an
  observed commit reads it from disk (about 2 ms for 10,000 two-dimensional rows). In WAL mode a
  connection's own commit also moves its snapshot, so write-then-query cycles pay this once per cycle; FTS5
  tables behave the same. In rollback mode own commits keep the cache.
- Writes now cost a b-tree write and a commit. `rtree_range` is unchanged.
- A file with an R-tree table could not be attached, as for FTS5. Since PLAN W6.10 both work in attached
  and temp databases; the content table lives beside the virtual table.
