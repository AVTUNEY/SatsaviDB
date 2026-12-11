# Module docs

One doc (or folder) per ownership area of the source tree. Read the doc for the area you change before
editing it, and update it in the same change when invariants, process-wide state or recipes change.

## Index

| Area | Doc | Source |
|---|---|---|
| Public API | [api/](api/README.md): [flow](api/flow.md) | `src/SatsaviDB/Api` |
| Built-in functions | [functions.md](functions.md) | `src/SatsaviDB/Functions` |
| Compiler front end | [compiler/](compiler/README.md): [parsing](compiler/parsing.md), [binding](compiler/binding.md), [logical](compiler/logical.md), [schema](compiler/schema.md), [statements](compiler/statements.md), [expressions](compiler/expressions.md), [select](compiler/select.md), [virtual tables](compiler/virtual-tables.md) | `src/SatsaviDB/Compiler` (except `Planning`) |
| Planning and code generation | [planning/](planning/README.md): [access paths](planning/access-paths.md), [aggregation](planning/aggregation.md), [code generation](planning/code-generation.md), [core models](planning/core-models.md), [joins](planning/joins.md), [sorting](planning/sorting.md), [sources and CTEs](planning/sources-and-ctes.md), [windows](planning/windows.md) | `src/SatsaviDB/Compiler/Planning` |
| VDBE execution | [execution/](execution/README.md): [statement lifecycle and pooling](execution/statement-lifecycle-and-pooling.md), [memory and records](execution/memory-and-records.md), [opcodes](execution/opcodes.md), [cursors](execution/cursors.md), [aggregation](execution/aggregation.md), [sorting](execution/sorting.md), [joins and windows](execution/joins-and-windows.md), [virtual tables](execution/virtual-tables.md) | `src/SatsaviDB/Execution` |
| Storage | [storage/](storage/README.md): [file format](storage/file-format.md), [B-tree](storage/btree.md), [pager and cache](storage/pager-and-cache.md), [WAL](storage/wal.md), [rollback journal](storage/rollback-journal.md), [concurrency and locking](storage/concurrency-and-locking.md), [VFS](storage/vfs.md), [indexes](storage/indexes.md) | `src/SatsaviDB/Storage` |
| Infrastructure | [infrastructure.md](infrastructure.md) | `src/SatsaviDB/Infrastructure` |
| `satsavi` CLI | [console.md](console.md) | `src/SatsaviDB.Console` |
| Desktop Studio and samples | [desktop.md](desktop.md) | `src/SatsaviDB.Desktop`, `samples` |
| Benchmarks | [benchmarks.md](benchmarks.md) | `benchmarks/SatsaviDB.Benchmarks` |

Tests and gates are documented in [../testing.md](../testing.md) and [../qualification/](../qualification/README.md).

## Module template

```
# <Area name>

**Purpose.** 2–4 sentences.
**Folder / namespace.** Paths and namespaces.
**Depends on / used by.** Other areas.

## Invariants
- Rules the code relies on, verified in code. Cite `path` + type/method name.

## Key types
| Type | File | Role |

## Flow
Main lifecycle or data flow.

## Process-wide state
Every static, [ThreadStatic], pool or cache: what it holds, key, owner, reset/invalidation,
whether it can carry data between connections or databases.

## Tests
Test files covering the area.

## How to change it
Recipes: "to add X, touch A, B, C; add tests in D".

## Known issues and risks
Only with evidence (path + symbol + observation). Mirror confirmed bugs into docs/PLAN.md.
```

## Writing rules

- At most 300 lines per file; split into a folder with a `README.md` index when needed.
- Reference code by `path` and symbol name, never by line number.
- Only state what the code does; prefix inferences with "Unverified:".
- Plain English, sentence-case headings, no emojis.
