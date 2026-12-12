# ADR-0016. Schema format 5 for trigger and virtual-table catalog rows

Status: accepted
Date: 2026-12-12

## Context
ADR-0005 started writing `trigger` rows and `CREATE VIRTUAL TABLE` rows (FTS5, fts5vocab) to
`satsavi_master` inside schema format 4. Builds that predate it read such files wrongly: they ignore
trigger rows, so triggers silently stop firing (a data-integrity failure, not an error), and they fail
the open with `Corrupt` on a virtual-table row (rootpage 0). ADR-0005 left the header unchanged and
deferred the bump to an owner decision (PLAN W5.17); the owner approved it.

The header already has the field for this: the schema format at offset 44 (`DbHeader.SchemaFormatOffset`,
meta index `BTreeConstants.FileFormat`). Every build checks it on open (`Pager.ReadDatabaseHeaderState`:
`Corrupt` when it is above `FileFormatVersion.Current`) and in `SatsaviFileFormat.Inspect` (`NotADb`).
SQLite uses the same field as "the oldest format that can read this file": a new feature raises it with
`sqlite3MinimumFileFormat` in the transaction that first needs it, and it is never lowered.

Two options were considered:
1. Write 5 on every write transaction (or for every new file). Every file this build touches becomes
   unreadable to older builds, also files that contain nothing they would misread.
2. Raise to 5 only when a row that format 4 cannot express is written. Files without such rows stay
   readable by older builds and keep their bytes.

## Decision
Option 2, following SQLite:

- `FileFormatVersion.Current = 5` (`TriggersAndVirtualTables`). This build reads formats 1-5 and
  rejects 6 and above, unchanged in mechanism. `SatsaviFileFormat.CurrentSchemaFormat` (public constant)
  becomes 5; manifest and fingerprint updated.
- New files are created with format 4 (`FileFormatVersion.Baseline`, `BTree.InitDatabasePage`).
- `CatalogWriter.InsertRow` emits `ReadCookie`/`Ge`/`SetCookie` on meta index 2 before it inserts a
  `trigger` row or a `CREATE VIRTUAL TABLE` row: if the header format is below 5 it is set to 5 in the
  same write transaction, so the catalog row and the header become durable together (journal or WAL
  commit of page 1) and a rollback undoes both.
- The format is never lowered (dropping the last trigger keeps 5), as in SQLite.
- No byte of format 4 is reinterpreted: format 5 is format 4 plus the two row kinds. Page, record,
  WAL and journal layouts are unchanged; read/write versions (offsets 18/19) stay 1.

Policy check (`docs/file-format-policy.md`): the engine writes only current encodings (no format-4
encoding differs from format 5); it reads every older supported version; no existing fixture is
modified; recovery, backup, restore and integrity check need no change because they are format-blind
for these rows. No fixture is added now because no release is being cut; the next release fixture
must contain a trigger and an FTS5 table so format 5 is pinned by `FileFormatCompatibilityTests`.

## Consequences
- An older build opening a file with a trigger or FTS table refuses it (`Corrupt` on open, `NotADb` in
  `Inspect`) instead of running without the triggers. Files without them still open in older builds.
- The v1.0 fixture (format 4) opens, backs up and restores unchanged. A copy that gains a trigger is
  upgraded in place by the same transaction (`SchemaFormatUpgradeTests`).
- `ALTER TABLE` text rewrites, view rows and FTS shadow `_content` tables do not raise the format: older
  builds read the first, ignore view rows as they always did, and see the third as a normal table.
- `docs/sqlite-compatibility.md` (C1) still says "schema format 4"; it needs the owner's edit.
