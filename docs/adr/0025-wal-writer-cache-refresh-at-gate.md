# ADR-0025. Refresh the WAL writer cache once at the writer gate

Status: accepted
Date: 2026-12-12

## Context
The production benchmark gate failed on concurrent autocommit writers after the schema-persistence fixes
(PLAN W5.49): the writer gate checked the schema cookie, which loaded page 1, and the transaction start then
cleared the whole page cache and loaded page 1 again whenever more than one connection was open.
Measurement and attribution: `docs/perf/commit-path-2026-12.md`.

## Decision
For an autocommit WAL writer, the full cache clear that the transaction start would perform runs at the writer
gate, before the schema-cookie check, so page 1 is read once per write. The skip applies only while the writer
role is held until commit; any later snapshot move still clears the cache, and the skip is cancelled by the next
transaction start or when the writer role is released.

## Consequences
- Visible content and snapshot semantics are unchanged: the writer still starts from the latest published
  snapshot with an empty cache. Pinned by `Concurrency/WalWriterCacheRefreshTests` (row and DDL visibility, read
  counts) and the `alternating_wal_autocommit` allocation baseline.
- The production gate passes all 126 measurements with unchanged limits.
