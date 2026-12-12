# SatsaviDB documentation map

Start with `CLAUDE.md` (rules) and `PLAN.md` (status, next work). Then go to the module that owns the
behavior you are changing.

## Orientation

| Doc | Use it for |
|---|---|
| [PLAN.md](PLAN.md) | Health snapshot, prioritized work items, approval-required list |
| [CODING.md](CODING.md) | Layering, hot vs cold path, state ownership and pooling, errors, SQL semantics, style |
| [PROMPTS.md](PROMPTS.md) | Ready-made prompts for bug fixes, SQL features, perf packages, comment migration, reviews |
| [adr/](adr/README.md) | Design decisions and the ADR template |

## Engine modules

| Area | Doc | Source |
|---|---|---|
| Public API (connection, command, reader, transactions, config) | [modules/api/](modules/api/README.md) | `src/SatsaviDB/Api` |
| Compiler front end (parse, bind, logical plan, statements) | [modules/compiler/](modules/compiler/README.md) | `src/SatsaviDB/Compiler` |
| Query planning and code generation | [modules/planning/](modules/planning/README.md) | `src/SatsaviDB/Compiler/Planning` |
| VDBE execution | [modules/execution/](modules/execution/README.md) | `src/SatsaviDB/Execution` |
| Storage (B-tree, pager, WAL, VFS, locking) | [modules/storage/](modules/storage/README.md) | `src/SatsaviDB/Storage` |
| Infrastructure (pools, caches, codecs) | [modules/infrastructure.md](modules/infrastructure.md) | `src/SatsaviDB/Infrastructure` |
| Built-in SQL functions | [modules/functions.md](modules/functions.md) | `src/SatsaviDB/Functions` |
| `satsavi` CLI | [modules/console.md](modules/console.md) | `src/SatsaviDB.Console` |
| Desktop Studio | [modules/desktop.md](modules/desktop.md) | `src/SatsaviDB.Desktop` |
| Benchmarks | [modules/benchmarks.md](modules/benchmarks.md) | `benchmarks/SatsaviDB.Benchmarks` |

Full index with the module template: [modules/README.md](modules/README.md).

## Contracts and policies

| Doc | Content |
|---|---|
| [public-api/](public-api/README.md) | Supported public API (the API reference; no XML docs ship): connection, threading, disposal, commands, readers, transactions, errors, limits, VFS |
| [public-api-manifest.txt](public-api-manifest.txt) | Generated signature list pinned by `PublicApiSurfaceTests` |
| [file-format-policy.md](file-format-policy.md) | Format versions, immutable fixtures, migration protocol |
| [sqlite-compatibility.md](sqlite-compatibility.md) | Intentional differences from SQLite and known gaps |
| [production-hardening.md](production-hardening.md) | Supported profile, release gates, release blockers |
| [operations.md](operations.md) | Configuration, health states, backup/restore, incident steps |

## Testing, qualification and performance

| Doc | Content |
|---|---|
| [testing.md](testing.md) | Test layout, kinds of tests, isolation rules, focused runs |
| [qualification/](qualification/README.md) | Gate scripts, CI workflows, durability, power-loss, soak, release gate |
| [perf/](perf/) | Scale optimization record and allocation review |
