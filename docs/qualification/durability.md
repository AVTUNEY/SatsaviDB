# Durability and randomized correctness gates

Two scripts drive the deterministic durability tests and the seeded
correctness campaigns. Both run tests from `tests/SatsaviDB.Tests`; see
[../testing.md](../testing.md) for how those tests are written.

## `tools/durability-gate.ps1`

Runs every deterministic fault-injection and crash-recovery test once.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Configuration` | `Release` | Build configuration |
| `-NoBuild` | off | Skip `dotnet build tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj` |

Test filter (`FullyQualifiedName~` each):
`FaultInjectingVfsTests`, `PagerCrashInjectionTests`, `PagerCrashRecoveryTests`,
`WalCrashRecoveryTests`, `WalIoFaultTests`, `StorageRecoveryTests`,
`RollbackJournalDurabilityTests`, `HardKill_AfterAcknowledgedCommits`.

- Pass criteria: `dotnet test` exits 0; prints
  `Durability fault-injection gate passed.`
- Artifacts: none beyond console output.
- CI: not called directly. The `durability` job runs the full suite plus its own
  filters (see [ci.md](ci.md)). `release-candidate-gate.ps1` calls it.
- Runtime: Unverified. It is a filtered subset of the suite; the CI job that
  covers similar tests has a 20-minute timeout.

## `tools/hardening-campaign.ps1`

Repeats three seeded tests once per seed, with seeds `BaseSeed`,
`BaseSeed + 1`, and so on.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Configuration` | `Release` | Build configuration |
| `-Seeds` | `10` | Number of seeds (must be >= 1) |
| `-DifferentialIterations` | `10000` | Sets `SATSAVI_DIFFERENTIAL_ITERATIONS` |
| `-SemanticIterations` | `10000` | Sets `SATSAVI_SEMANTIC_ITERATIONS` |
| `-TransactionSteps` | `10000` | Sets `SATSAVI_TRANSACTION_STEPS` |
| `-BaseSeed` | `731993` | First seed; also sets `SATSAVI_DIFFERENTIAL_SEED`, `SATSAVI_SEMANTIC_SEED`, `SATSAVI_TRANSACTION_SEED` |
| `-ArtifactDirectory` | empty | When set, writes evidence (below) |
| `-NoBuild` | off | Skip the test build |

Tests run per seed:

| Test | File |
| --- | --- |
| `GeneratedMutationAndQueryCampaign_MatchesSqlite` | `tests/SatsaviDB.Tests/Sql/SqliteDifferentialTests.cs` |
| `GeneratedNullAggregateAndJoinQueries_MatchSqlite` | `tests/SatsaviDB.Tests/Sql/SqliteSemanticDifferentialTests.cs` |
| `RandomizedTransactions_MatchReferenceModel` | `tests/SatsaviDB.Tests/Concurrency/TransactionModelHardeningTests.cs` |

Environment variables are restored to their previous values in a `finally`
block.

### Artifacts

With `-ArtifactDirectory <dir>` (relative paths resolve against the current
directory):

- `seed-<seed>.trx` and `seed-<seed>.log` per seed.
- `qualification-summary.json`: result, UTC start and end, configuration, seeds,
  per-seed and total iterations, `GitCommit`, `WorkingTreeClean`, and
  `WorkingTreeStatus`.
- `SHA256SUMS.txt` over the directory's files (excluding itself and
  `runner.*.log`).

### Pass criteria

Every seed's `dotnet test` exits 0. The script then prints the total
differential, semantic, and transaction-model iteration counts. A failing seed
stops the campaign; reproduce it by setting the three `*_SEED` variables to that
seed and running the same filter.

### CI usage

The `randomized-correctness` job in `production-gates.yml` (45-minute timeout):

| Trigger | `-Seeds` | `-DifferentialIterations` and `-TransactionSteps` |
| --- | --- | --- |
| push, pull_request | 5 | 2000 |
| schedule, workflow_dispatch | 100 | 10000 |

The job does not pass `-SemanticIterations`, so the semantic test always runs the
default 10000 iterations per seed.

`release-candidate-gate.ps1` calls it with `-HardeningSeeds` (default 5) and
`-HardeningIterations` (default 2000) for the same two parameters, again leaving
semantic iterations at the default.

Runtime: Unverified; bounded in CI by the 45-minute job timeout.
