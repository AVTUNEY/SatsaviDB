# ADR-0011. ADO.NET provider

Status: accepted (option 3, deferred until after 1.0.0-preview.1)
Date: 2026-12-12

## Context
The public API (`SatsaviConnection`, `SatsaviCommand`, `SatsaviDataReader`, `SatsaviTransaction`,
`SatsaviParameter`) mirrors ADO.NET names but derives only from `IDisposable`, not from
`System.Data.Common` (`DbConnection`, `DbCommand`, `DbDataReader`, `DbTransaction`, `DbParameter`,
`DbProviderFactory`). There are no async members.

Consequences today:
- Dapper, EF Core, Linq2Db, reporting tools and `DbProviderFactories` cannot use SatsaviDB.
- Applications cannot swap SQLite and SatsaviDB behind `DbConnection`.
- The custom API keeps the hot path free of `DbDataReader` virtual dispatch, boxing in `GetValue`,
  and the `DbParameterCollection` object model, which the allocation gates measure
  (`tests/SatsaviDB.Tests/Performance/ApiAllocationBaselineTests.cs`).

## Options
1. **No provider in v1.** Keep the allocation-optimized API only. Lowest risk; smallest audience.
2. **Change the core types to derive from `System.Data.Common`.** Maximum compatibility, but every public
   type changes, `DbDataReader` brings mandatory members (schema tables, `GetFieldValue<T>`, async
   variants) and the zero-allocation contract has to be re-qualified. Large public API change.
3. **Separate adapter package `SatsaviDB.Data`** (`SatsaviDbConnection : DbConnection`, etc.) that wraps the
   core types. The core API and its gates stay unchanged; the adapter carries ADO.NET conformance tests
   (a subset of the `AdoNet.Specification.Tests` style) and Dapper smoke tests. Async members complete
   synchronously, which matches embedded providers such as `Microsoft.Data.Sqlite`.

## Recommendation
Option 3 after `1.0.0-preview.1`: ship the core package first, then the adapter as its own preview.
It reaches Dapper users without touching the qualified engine API. EF Core support is a further,
much larger step (query translation, migrations, type mapping) and needs its own ADR.

## Decision
Option 3: a separate `SatsaviDB.Data` adapter package wrapping the core types, started after
`1.0.0-preview.1` ships. The core API and its allocation gates stay unchanged. No adapter code is written
before then; EF Core support needs its own ADR.
