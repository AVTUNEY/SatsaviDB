# ADR-0013. Writer role release per statement and rollback-journal durability fixes

Status: accepted
Date: 2026-12-12

Approved fixes from PLAN W5 that change locking or sync behaviour. Each section states the old
behaviour, the decision and its tests.

## 1. The writer role is released at the end of every autocommit statement (W5.20)

### Context
`SatsaviCommand` passed `retainForConnection: !_isDmlStatement` to `EnterWriterGate`, so after an
autocommit `CREATE`, `DROP` or `ALTER` the connection kept the in-process writer ticket and the
cross-process writer lock until it next ran a reader (`YieldWriterOwnership`) or closed. Every other
connection's write failed with `Busy` ("another connection owns this database's writer role") meanwhile.
In WAL FULL the group-commit path released the role during commit anyway, so only rollback modes and WAL
NORMAL were affected. Retention was introduced when the writer gate reopened the B-tree on each entry
("page-image WAL records cannot yet merge independently rebased autocommit writers"); DML moved to
transient leases later and DDL kept the old behaviour. No test depended on it. A failed
`BEGIN IMMEDIATE`/`EXCLUSIVE` also kept the role, and a failed `BEGIN EXCLUSIVE` left the pager in the
writer state holding RESERVED, so the next statement of that connection silently became a writer.

### Decision
- `EnterWriterGate` retains the lease only inside an explicit transaction; every autocommit statement,
  DDL included, releases it when the statement (or its reader) ends. The `retainForConnection`
  parameter is removed.
- The orderings retention could have protected are kept by existing steps: a DDL records its own schema
  cookie (`ObserveOwnSchemaCookie`) before the lease is disposed, and a writer re-entering the gate
  rebases through `DatabaseEnvironment.Attach` and the schema check of ADR-0012.
- `BeginTransactionDirect` releases the read snapshot and the writer role when `BeginTrans` fails.
  `Pager.Begin` giving up on EXCLUSIVE unlocks to SHARED and returns to the reader state, as SQLite does.

### Consequences
`Concurrency/WriterRoleReleaseTests`. A connection that runs many DDL statements in a row takes the
writer turn once per statement, like DML.
