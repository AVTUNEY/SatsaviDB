# Test architecture

The test project mirrors the runtime responsibility boundaries while remaining
one assembly with the shared `SatsaviDB.Tests` namespace.

| Directory | Ownership |
| --- | --- |
| `Sql` | SQL surface behavior, functions, constraints, joins, subqueries, and language features |
| `Compiler` | Tokenization, parsing, binding, logical planning, physical planning, and code generation |
| `Execution` | VDBE execution, registers, transient operators, pools, sorting, and result caches |
| `Storage` | B-tree, pager/page-cache behavior, indexes, records, and WAL storage structures |
| `Concurrency` | Writer admission, transactions, isolation, group commit, and multi-process coordination |
| `Durability` | Crash recovery, I/O faults, journals, corruption handling, and file-format compatibility |
| `Performance` | Allocation and performance regression gates |
| `Infrastructure` | Shared fixtures, helpers, and assembly configuration |

Physical folders do not define namespaces or test categories. Existing fully
qualified-name filters continue to work because class names and the test assembly
are unchanged.

Place new tests in the directory that owns the behavior under test. Cross-layer
tests belong to the highest-level boundary they primarily verify; durability and
performance tests always remain in their dedicated directories so release gates
are easy to audit.
