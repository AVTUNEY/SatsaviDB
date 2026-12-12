# ADR-0029. Identifiers keep their spelling and compare with ASCII case folding

Status: accepted
Date: 2026-12-12

## Context

SQLite reports every name the way it was written: result columns (`sqlite3_column_name`), aliases, `*`
expansion (declared column spelling), RETURNING, PRAGMA output, error messages and the `name`/`tbl_name`
of catalog rows. It compares names with `sqlite3StrICmp`, which folds `A`-`Z` only; every other character,
including non-ASCII letters, must match exactly (`Ä` and `ä` are different tables).

This engine lower-cased the whole statement before compiling any plan-cached statement
(`SqlNormalizer.Normalize`), so `SELECT 1 AS Qz` returned `qz`, `CREATE TABLE T` failed with
`table t already exists`, and new catalog rows stored lower-cased names. Names were compared with
`StringComparison.OrdinalIgnoreCase`, which also folds non-ASCII letters (PLAN W1b.8).

## Decision

- The plan cache keys on the SQL text exactly as given (plus the schema, statistics and LIKE keys) and the
  compiler always parses that text. Whitespace and spelling are part of the key because SQLite names an
  unaliased expression by its source text (`SELECT 1  +  2` is named `1  +  2`), so two spellings must not
  share a plan. `SqlNormalizer` is removed.
- Every comparison, dictionary and set of SQL names (tables, columns, indexes, triggers, views, CTEs,
  aliases, schemas, savepoints, functions, collations, pragmas, keywords) uses `SqlIdentifier`
  (`Infrastructure/Common/SqlIdentifier.cs`): equality folds ASCII letters only; the hash is
  `OrdinalIgnoreCase` for all-ASCII text (identical to ASCII folding there) and an ordinal hash of an
  ASCII-folded copy otherwise, so equal names always hash alike. File paths, connection-string keys,
  ADO.NET parameter names and `GetOrdinal` keep their .NET comparisons; sort orders used only as
  deterministic tie-breakers (`LogicalPhysicalPlanBuilder`, `FunctionRegistry.GetAllNames`) are unchanged.
- Function names stay upper-cased in `Expr.Name` for lookups; `Expr.Spelling` keeps the text for error
  messages.
- `SatsaviDataReader.GetOrdinal` returns the first exact match, then the first `OrdinalIgnoreCase` match,
  as Microsoft.Data.Sqlite does (no public signature change).

## File compatibility

No byte of the format changes. New CREATE statements store names as written. Catalog rows written by
older builds keep their lower-cased `name`/`tbl_name`: they are matched through `CatalogName` and never
rewritten, and objects take the spelling of their `sql` text. Older builds also wrote the AUTOINCREMENT
row of `satsavi_sequence` lower-cased in the creating session and, after a reopen, a second row in the
declared spelling; the counter is now read under ASCII folding taking the largest `seq`, and written to
the row it came from, so AUTOINCREMENT never reuses a rowid on such files.

## Consequences

- Statements that differ only in case or whitespace compile separately (lower plan-cache hit rate for such
  callers; one fewer string allocation per cache miss).
- Names that differ only in non-ASCII case are now distinct, as in SQLite. A file created by an older build
  with, for example, tables `Ä` and `ä` could not exist (the old build rejected the second), so no stored
  object becomes unreachable.
- Tests: `Sql/IdentifierCaseDifferentialTests.cs` (differential against SQLite 3.50.4, reopen, legacy
  catalog rows, plan cache, `GetOrdinal`); all differential helpers compare messages and transcripts exactly.
