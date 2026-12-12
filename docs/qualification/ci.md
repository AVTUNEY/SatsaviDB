# CI workflows

Two GitHub Actions workflows live in `.github/workflows/`. All jobs use
`actions/checkout@v4` and `actions/setup-dotnet@v4` with `dotnet-version: '10.0.x'`.

## Status (open issue)

| Workflow | File | GitHub state | Last run |
| --- | --- | --- | --- |
| `production-gates` | `production-gates.yml` | `disabled_manually` | 2026-07-18 (push to `main`, success) |
| `power-loss-qualification` | `powerloss-qualification.yml` | active | none listed by `gh run list` |

Because `production-gates` is disabled, pushes, pull requests, and the nightly
schedule run no gates. Re-enable it with `gh workflow enable production-gates`
(Unverified: whether it was disabled deliberately, for example to save runner
minutes, is not recorded in the repository). Until then, run
`tools/release-candidate-gate.ps1` locally before merging.

### Local verification after the restructure (2026-12-12, macOS arm64, pwsh 7.4)

Every path, project, filter and script the workflow references exists. Each job's
commands were run locally:

| Job | Result |
| --- | --- |
| `package-contract` | passed |
| `native-cli` | passed (osx-arm64 only; Linux and Windows not run) |
| `durability` | full suite 1713/1715: `MemoryDatabaseStorageTests` failed twice, the intermittent cross-database leak tracked as W1.1 in `docs/PLAN.md`; power-cut smoke and the non-Windows filter (18 tests) passed; the Windows filter (26 tests) passed on macOS |
| `file-performance` | passed (`-SkipTiming`, 126 measurements) |
| `randomized-correctness` | passed (5 seeds x 2000) |
| `ext4-device-loss` | passed with 3 cuts each for ext4/wal and xfs/delete in Docker Desktop (linux/arm64, device-mapper available); the 100-cut runs were not repeated locally |
| `storage-soak` | not run (60-minute job; same filter as the durability tests) |

Fixed while verifying:

- Multi-line `shell: pwsh` steps only fail on the last command's exit code. A
  script that ends with `exit 1` does not stop the step, so a failing
  `powercut-campaign.ps1` or `docker-powercut-campaign.ps1` run was hidden by a
  later passing one. Both steps now loop and stop on the first non-zero
  `$LASTEXITCODE`.
- `tools/package-smoke.ps1` restored the consumer through the global NuGet
  cache. A package with the same version restored earlier was reused, so a
  local rerun could test a stale package. It now restores into a fresh
  `artifacts/package-smoke/consumer-packages` folder.
- `.dockerignore` excludes `artifacts` and `perf-results`, which are large
  local outputs and were sent as Docker build context.

## `production-gates.yml`

Triggers: `push` to `main`, every `pull_request`, `schedule` cron `17 2 * * *`
(02:17 UTC daily), and `workflow_dispatch` with the boolean input
`release_candidate` (default `false`).

| Job | Runs on | Timeout | When | What it runs |
| --- | --- | --- | --- | --- |
| `source-hygiene` | ubuntu | 10 min | always | `scripts/check-comments.sh --all` (no comments in any tracked `.cs` file, ADR-0001); `dotnet build src/SatsaviDB/SatsaviDB.csproj -p:CheckUnusedUsings=true` (IDE0005, see below) |
| `package-contract` | ubuntu | 15 min | always | `dotnet restore SatsaviDB.slnx`; `tools/package-smoke.ps1 -Configuration Release -NoRestore` |
| `native-cli` | ubuntu, macOS, Windows (`fail-fast: false`) | 20 min | always | `tools/native-cli-smoke.ps1 -Configuration Release` |
| `durability` | ubuntu, macOS, Windows (`fail-fast: false`) | 20 min | always | Full test suite; power-cut smoke; OS-specific shared-WAL filter (below) |
| `file-performance` | ubuntu | 15 min | always | `tools/production-benchmark-gate.ps1 -SkipTiming`; `tools/scale-qualification.ps1 -Profile smoke -NoBuild`; uploads `scale-smoke` |
| `file-performance-timing` | ubuntu | 15 min | always, `continue-on-error` (advisory) | `tools/production-benchmark-gate.ps1 -TimingProfile HostedRunner -ResultsFile artifacts/benchmarks/timing.csv`; uploads `benchmark-timing` |
| `randomized-correctness` | ubuntu | 45 min | always | `tools/hardening-campaign.ps1 -NoBuild -ArtifactDirectory artifacts/hardening` (5 seeds x 2000 on push/PR; 100 x 10000 on schedule/dispatch, for differential, semantic and transaction iterations alike); uploads `hardening-campaign` |
| `storage-soak` | ubuntu | 75 min | schedule, dispatch | `tools/storage-soak.ps1 -DurationMinutes 60 -NoBuild` |
| `ext4-device-loss` | ubuntu | 30 min | schedule, dispatch | Docker image build, six campaigns, manifest + validation, uploads `powercut-ci-device-loss` |
| `release-candidate` | ubuntu | 120 min | dispatch with `release_candidate: true` | `tools/release-candidate-gate.ps1 -SkipTiming` |

### `source-hygiene` job

`scripts/check-comments.sh --all` fails on any `//`, `/* */`, `///` or
`#region` in a tracked `.cs` file. The second step exists because XML
documentation generation is off (`Directory.Build.props`, ADR-0001): Roslyn
runs IDE0005 (unnecessary `using`, a warning for `src/SatsaviDB/Api` and
`src/SatsaviDB/Storage/VirtualFileSystem` in `.editorconfig`) during a build
only when documentation comments are parsed. A normal build suppresses the
`EnableGenerateDocumentationFile` notice and so does not check IDE0005;
`-p:CheckUnusedUsings=true` turns `GenerateDocumentationFile` back on (with
CS1591 suppressed) for this one build so the check still runs. Run the same
command locally after editing `using` directives in those folders.

### `durability` job steps

1. `dotnet restore SatsaviDB.slnx`.
2. `dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj -c Release --no-restore --blame-hang --blame-hang-timeout 2m`
   (the comment notes Windows runners can be silent for over 30 s in a valid
   bulk-storage test).
3. `tools/powercut-campaign.ps1 -Iterations 2 -NoBuild` for `delete`,
   `truncate`, `wal`, stopping on the first non-zero exit code.
4. Non-Windows filter: `SeededProcesses_WritersReadersAndCheckpointsPreserveEveryCommit`,
   `SeededHardKillCampaign_AlwaysReopensWithIntegrity`,
   `HardKill_AfterAcknowledgedCommits`, `WalIoFaultTests`, `WalIndexFileTests`.
5. Windows filter: `WriterLock_SerializesIndependentIndexHandles`,
   `WalCommit_FromSecondProcess_BecomesVisibleToExistingConnection`,
   `HardKill_AfterAcknowledgedCommits`, `WalCrashRecoveryTests`,
   `WalIoFaultTests`.

### `ext4-device-loss` job

Builds `tools/powercut-docker/Dockerfile` as `satsavidb-powercut:ci`, then runs
100 cuts each with evidence in `${{ runner.temp }}/powercut`:

| Filesystem | Journal | Seed |
| --- | --- | --- |
| ext4 | delete | 915000 |
| ext4 | truncate | 916000 |
| ext4 | wal | 917000 |
| xfs | delete | 918100 |
| xfs | truncate | 918200 |
| xfs | wal | 918300 |

The campaigns stop on the first failing run. Then the job takes ownership of
the container-written files (`sudo chown`), builds a manifest with
`tools/new-device-loss-manifest.ps1`, and checks it with
`tools/validate-powerloss-evidence.ps1 -MinimumCuts 100` (simulated evidence,
not `-RequirePhysical`). The evidence directory, including `manifest.json`, is
always uploaded as artifact `powercut-ci-device-loss` (14 days).

### Advisory timing and release-candidate jobs

`file-performance-timing` enforces latency and throughput with the
`HostedRunner` profile of `production-benchmark-gate.ps1` (budgets in
[benchmarks-and-perf-gates.md](benchmarks-and-perf-gates.md)). It is marked
`continue-on-error: true`, so a miss is shown on the run without blocking
merges; the raw CSV is uploaded for comparison. Strict timing (the script's
default) is still only meaningful on a controlled machine.

`release-candidate` runs the whole composed gate on demand. Hosted runners use
`-SkipTiming`; run it with strict timing on a controlled machine before tagging.

## `powerloss-qualification.yml` (`power-loss-qualification`)

Trigger: `workflow_dispatch` only, input `iterations` (required, default
`10000`, cuts per filesystem and journal mode).

Job `linux-device-loss` (ubuntu, 360 min, `fail-fast: false`), matrix:

| Filesystem | Journal | Seed |
| --- | --- | --- |
| ext4 | delete | 920100 |
| ext4 | truncate | 920200 |
| ext4 | wal | 920300 |
| xfs | delete | 921100 |
| xfs | truncate | 921200 |
| xfs | wal | 921300 |

Steps: build image `satsavidb-powercut:qualification`; run
`tools/docker-powercut-campaign.ps1 -Filesystem <fs> -JournalMode <j> -Iterations <n> -Seed <s> -EvidenceDirectory ${{ runner.temp }}/powercut -NoBuild`;
take ownership of the evidence; build the per-cell manifest with
`tools/new-device-loss-manifest.ps1` and validate it with
`tools/validate-powerloss-evidence.ps1 -MinimumCuts <n>`; always upload
`${{ runner.temp }}/powercut` as artifact `powercut-<fs>-<journal>` with
30-day retention.

The output is simulated device-loss evidence (see [powerloss.md](powerloss.md)).

## Gaps

- `production-gates` disabled (above).
- No workflow runs `tools/perf-summary.ps1` or the audit tools.
  `tools/durability-gate.ps1` runs only inside `release-candidate`; its tests
  are part of the `durability` job's full-suite run.
- Timing budgets are advisory in CI (`file-performance-timing`); the blocking
  `file-performance` job still uses `-SkipTiming`.
- No job caches NuGet packages or publishes the full suite's `.trx` results.
