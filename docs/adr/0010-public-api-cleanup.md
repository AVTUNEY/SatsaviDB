# ADR-0010. Public API cleanup before 1.0.0-preview.1

Status: accepted
Date: 2026-12-12

## Context
A review of the public API layer (PLAN W1.5, W1.7–W1.12) found behaviour that
contradicts ADO.NET and SQLite conventions, and public members that do nothing.
The owner approved the public API changes needed to fix them while the package
is still pre-release. Each change below names the PLAN item and the tests that
pin it. The surface is pinned by `docs/public-api-manifest.txt` and
`PublicApiSurfaceTests`.

## Decision

### Commands are not pooled (W1.8)
`SatsaviConnection.CreateCommand` used to rent from a process-wide
`SatsaviCommandPool`, and `SatsaviCommand.Dispose` returned every command
(even ones created with `new`) to it. A disposed reference was handed to the
next caller, so a stale reference executed the new owner's SQL and a second
`Dispose` cleared the new owner's state. No token can tell two holders of the
same object apart, so the pool is removed: `CreateCommand` allocates, and a
disposed command stays disposed. Signatures are unchanged; the behaviour now
matches ADO.NET providers.

Cost: one command object (112 bytes) per `CreateCommand`. The allocation
baseline `command_rent_return = 0` measured the pool and is replaced by
`command_create_dispose = 112`. Prepared re-execution and reader paths are
unchanged (0 B/op). Tests: `CommandLifecycleTests.StaleCommandReference_*`,
`DisposingDirectlyConstructedCommand_*`.

## Consequences
- Code that kept using a command after `Dispose` now gets
  `ObjectDisposedException` instead of silently sharing state.
- Applications that create a command per query allocate one more object per
  query; reuse a prepared command on hot paths.
