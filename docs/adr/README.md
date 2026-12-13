# Architecture decision records

One file per decision: `NNNN-short-title.md`, numbered in order, never renumbered. An ADR is written before
work that needs approval (see `CLAUDE.md`) and updated with the outcome. Superseded ADRs stay, with a link
to the replacement.

## Template

```
# ADR-NNNN. Title

Status: proposed | accepted | rejected | superseded by ADR-MMMM
Date: YYYY-MM-DD

## Context
What forces the decision. Evidence, measurements, constraints.

## Decision
What we do, stated so it can be checked.

## Consequences
What gets easier or harder; migration; follow-up work (link PLAN items).
```

## Index

| ADR | Title | Status |
|---|---|---|
| [0001](0001-agent-rules-and-documentation.md) | Agent rules, no code comments, documentation layout | accepted |
| [0002](0002-sqlite-nine-byte-varint.md) | Write nine-byte varints in the SQLite layout | accepted |
| [0003](0003-leaving-wal-mode.md) | Leaving WAL mode checkpoints, deletes the WAL and requires sole access | accepted |
| [0004](0004-storage-ordering-fixes.md) | Storage sync and lock ordering fixes from the W1c review | accepted |
| [0005](0005-catalog-rows-for-triggers-views-and-virtual-tables.md) | Catalog rows for triggers, views, ALTER TABLE and FTS tables | accepted |
| [0009](0009-execution-buffer-ownership-and-reuse-validity.md) | Execution buffer ownership and reuse validity | accepted |
| [0010](0010-public-api-cleanup.md) | Public API cleanup before 1.0.0-preview.1 | accepted |
| [0011](0011-ado-net-provider.md) | ADO.NET provider | accepted: separate adapter package after the preview (not started) |
| [0012](0012-rollback-mode-change-detection.md) | Rollback-mode change detection through the header change counter | accepted |
| [0013](0013-writer-role-release-and-journal-durability.md) | Writer role release per statement; rollback-journal durability fixes | accepted |
| [0014](0014-foreign-keys.md) | Foreign key enforcement follows SQLite (off by default, actions, deferred keys) | accepted |
| [0016](0016-schema-format-5-for-trigger-and-virtual-table-rows.md) | Schema format 5 for trigger and virtual-table catalog rows | accepted |
| [0017](0017-temp-schema-design.md) | TEMP schema: design and blocking issues | accepted (implemented by ADR-0020, ADR-0021) |
| [0018](0018-statement-level-rollback.md) | Statement-level rollback of a failed statement | accepted |
| [0019](0019-autoincrement-sequence-table.md) | AUTOINCREMENT keeps its high-water mark in `satsavi_sequence` | accepted |
| [0020](0020-attached-database-transactions-and-super-journal.md) | Attached databases join the transaction; super-journal for multi-file commits | accepted |
| [0021](0021-schema-namespaces-name-search-order-and-temp.md) | Schema namespaces, name search order and the TEMP database | accepted |
| [0022](0022-int-primary-key-rowid-alias.md) | SQLite's rowid-alias rule for new tables, gated by schema format 6 | accepted |
| [0023](0023-collated-and-exact-index-key-order.md) | Collated and exact index key order (schema format 7) | accepted |
| [0025](0025-wal-writer-cache-refresh-at-gate.md) | Refresh the WAL writer cache once at the writer gate | accepted |
| [0026](0026-wal-open-reconciliation-under-writer-lock.md) | Reconcile `-shm` on WAL open only under the writer lock | accepted |
| [0028](0028-persisted-autoindexes.md) | Autoindexes for UNIQUE and PRIMARY KEY stay in memory until a format gate exists | proposed |
| [0029](0029-identifier-spelling-and-ascii-case-folding.md) | Identifiers keep their spelling; names compare with ASCII case folding | accepted |
| [0030](0030-persistent-rtree-tables.md) | R-tree tables keep their definition and rows in the database file | accepted |
| [0031](0031-checkpoint-refresh-under-writer-lock.md) | Refresh the checkpointer's WAL view only under the writer lock | accepted |
| [0032](0032-vacuum-repacks-and-shrinks-the-database.md) | `VACUUM` repacks every tree and commits a smaller database | accepted |
| [0033](0033-load-the-schema-from-one-snapshot.md) | Load the schema from one snapshot | proposed |

## Decisions recorded elsewhere (to backfill as ADRs when touched)

| Topic | Current source |
|---|---|
| File format v1, immutable fixtures, copy-based migration (schema formats 5 and 6: ADR-0016, ADR-0022) | `docs/file-format-policy.md` |
| Supported production profile, release gates, power-loss evidence rule | `docs/production-hardening.md` |
| Writer cache 8,000 pages for scale ingest, 2,000-page default, 500-page readers | `docs/perf/scale-optimization/` (OPT-03, OPT-05) |
| Conservative full B-tree cache refresh on externally published WAL snapshots | `docs/perf/scale-optimization/` (execution summary) |
| Approval-required work list | `docs/PLAN.md` |
