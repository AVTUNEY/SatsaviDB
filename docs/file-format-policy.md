# SatsaviDB file-format policy

SatsaviDB database files use the `SatsaviDB v1.0` header and schema formats 4 to 7 (`FileFormatVersion.Current` = 7). A file is written with the lowest schema format that can read every catalog row and index it holds: 4, raised to 5 in the transaction that writes the first trigger or virtual-table row ([ADR-0016](adr/0016-schema-format-5-for-trigger-and-virtual-table-rows.md)), to 6 by the first `satsavi_rowid_rule` row ([ADR-0022](adr/0022-int-primary-key-rowid-alias.md)), and to 7, with every index rebuilt in collated and exact key order, by the first statement that needs that order ([ADR-0023](adr/0023-collated-and-exact-index-key-order.md)). The engine rejects unknown read/write versions and schema formats newer than `FileFormatVersion.Current`; it never silently opens a future format.

## Compatibility rules

- Existing fields and page encodings are immutable within a released format.
- Additive metadata must use reserved header bytes or a versioned page structure.
- A change that alters interpretation of existing bytes requires a new read/write version.
- The engine may read older supported versions, but writes only the current version.
- Removing read support requires a major release and a documented offline migration tool.
- Recovery, backup, restore, and integrity checking must support every readable version.

## Release fixture gate

Before publishing a release, add an immutable `.satsavi` fixture under `SatsaviDB.Tests/Fixtures/<release>/` containing:

- tables with integer, text, blob, null, and overflow values;
- primary and secondary indexes;
- user/application version values;
- both an empty and populated freelist;
- the release number and SHA-256 hash in `manifest.json`.

Compatibility tests must open every fixture read-only in intent, run `PRAGMA integrity_check`, verify its manifest queries, back it up, and restore that backup. Fixtures are never regenerated in place. The repository contains the immutable `v1.0/basic.satsavi` fixture and its SHA-256 manifest. Every release must add a new fixture directory before tagging; an existing fixture or manifest must never be rewritten.

## Migration protocol

Migrations are offline and copy-based: open the source with an engine that supports its format, create a new destination, copy logical content in one consistent snapshot, validate it, then switch application configuration. In-place byte rewriting is prohibited.
