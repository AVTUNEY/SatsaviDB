# Runtime source architecture

The runtime source tree is organized by ownership. Physical directories do not
define public namespaces; namespaces were intentionally preserved during the
layout migration.

| Directory | Ownership |
| --- | --- |
| `Api` | Public connection, command, reader, parameter, transaction, configuration, diagnostics, and core contract types |
| `Compiler` | SQL parsing, syntax, binding, logical optimization, physical planning, and statement code generation |
| `Execution` | VDBE core, opcode operations, cursors, records, memory, aggregation, sorting, joins, windows, and virtual-table execution |
| `Storage` | B-tree, pager/cache, WAL, persistent indexes, writer coordination, and virtual-file-system implementations |
| `Infrastructure` | Internal caching, codecs, shared helpers, memory pools, SIMD, statistics, and threading primitives |
| `Functions` | Built-in scalar and aggregate SQL functions |
| `Diagnostics` | Internal benchmark and runtime diagnostics |
| `Properties` | Assembly metadata |

Within `Compiler/Planning`, files are grouped by access paths, aggregation,
joins, sorting, sources, windows, core plan models, and code generation. Within
`Execution`, partial executor files live beside the state or opcode family they
own.

New files should be placed with the component that owns their state and
lifecycle. Avoid recreating generic root-level buckets or adding new files to a
directory solely because its namespace happens to match.
