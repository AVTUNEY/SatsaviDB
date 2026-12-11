# ADR-0002. Write nine-byte varints in the SQLite layout

Status: accepted
Date: 2026-12-12

## Context
Varints (B-tree cell rowids and payload lengths, interior divider keys, record and index headers) are
documented in `docs/modules/storage/file-format.md` as SQLite varints: 1-9 bytes, big-endian 7-bit groups
with the high bit as continuation, and a ninth byte that carries 8 full bits. Every reader follows that
layout (`BTree.ReadVarInt64`, `BTree.ReadVarIntSlow`, `VdbeExecutor.ReadVarintSlow`,
`VdbeExecutor.TryReadRecordVarInt`, `PersistentIndexStore.TryReadVarint`).

The only writer, `BTree.WriteVarInt` (also reached through `WriteVarIntStatic` by the record codec and
`PersistentIndexStore`), emitted values above `2^56 - 1` as nine 7-bit groups. That drops bit 63 and
shifts the low byte, so the reader decodes a different value. Every negative rowid is such a value as a
`ulong`. Reproduced through the public API: rowid `-1` read back as `-129`, `2^56` as `2^57`,
`long.MinValue` as `0` (PLAN W0.5). Values below `2^56` were already written correctly.

`IntegrityChecker.CheckBtreePage` also started its strictly-increasing key check from `long.MinValue`,
so a table whose first rowid is `long.MinValue` was reported as corrupt.

## Decision
- `BTree.WriteVarInt` writes values `> 0x00FF_FFFF_FFFF_FFFF` in the SQLite nine-byte layout
  (`WriteNineByteVarInt`: low 8 bits in byte 9, the remaining 56 bits in eight 7-bit groups, all with the
  continuation bit). Shorter encodings are unchanged byte for byte.
- Readers are unchanged. The documented format is the reference, so this is a writer bug fix, not a
  format change: no existing byte is reinterpreted, and `FileFormatVersion.Current` stays 4.
- The integrity checker compares a key only against a previous key on the same page.

## Consequences
- Rowids and integer-key index keys over the full `long` range round-trip, sort and seek correctly
  (`tests/SatsaviDB.Tests/Storage/VarIntRoundTripTests.cs`, file, reopen, page splits and `:memory:`).
- Existing files: values below `2^56` (every non-negative rowid in practice, and every header length and
  serial type) were written in the correct layout and read identically. A file written by an older build
  that holds a negative or `>= 2^56` rowid already decoded to the wrong rowid under the old reader and
  still does; the bytes are not repaired. Such files should be migrated by copy (`docs/file-format-policy.md`)
  after reading the rows through a build that understood them, which no released build did. The v1.0
  fixture holds only rowid 1 and is unaffected (`FileFormatCompatibilityTests`).
- Ordinary integer columns are stored with `VdbeMem.SerialPut` (fixed-width big-endian), not as varints,
  and were never affected.
