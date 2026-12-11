# Qualification gates

SatsaviDB qualifies releases with PowerShell scripts in `tools/` that wrap
`dotnet test` filters, the benchmark harness, and power-cut tooling. CI runs them
from `.github/workflows/`. Background and policy are in
[../production-hardening.md](../production-hardening.md); this folder documents
the scripts themselves.

## Gate families

| Family | Scripts | Doc |
| --- | --- | --- |
| Durability and randomized correctness | `durability-gate.ps1`, `hardening-campaign.ps1` | [durability.md](durability.md) |
| Power loss | `powercut-campaign.ps1`, `docker-powercut-campaign.ps1`, `powercut-docker/`, `new-device-loss-manifest.ps1`, `validate-powerloss-evidence.ps1` | [powerloss.md](powerloss.md) |
| Performance | `production-benchmark-gate.ps1`, `perf-summary.ps1` | [benchmarks-and-perf-gates.md](benchmarks-and-perf-gates.md) |
| Soak and scale | `storage-soak.ps1`, `scale-qualification.ps1` | [soak-and-scale.md](soak-and-scale.md) |
| Release composition and packaging | `release-candidate-gate.ps1`, `package-smoke.ps1`, `native-cli-smoke.ps1` | [release-gate.md](release-gate.md) |
| CI wiring | `production-gates.yml`, `powerloss-qualification.yml` | [ci.md](ci.md) |

## Script quick reference

| Script | What it runs | CI job | Artifacts |
| --- | --- | --- | --- |
| `durability-gate.ps1` | Fault-injection and crash-recovery test filter | none directly (called by `release-candidate-gate.ps1`) | console only |
| `hardening-campaign.ps1` | Seeded SQLite differential, semantic differential, transaction-model tests per seed | `randomized-correctness` | optional `-ArtifactDirectory`: `seed-<n>.trx`, `seed-<n>.log`, `qualification-summary.json`, `SHA256SUMS.txt` |
| `storage-soak.ps1` | Shared-WAL, hard-kill, fault, recovery filter in a loop until a deadline | `storage-soak` | console only |
| `production-benchmark-gate.ps1` | Harness scenarios with VFS instrumentation, checked against budgets | `file-performance` (`-SkipTiming`), `file-performance-timing` (`-TimingProfile HostedRunner`, advisory) | optional `-ResultsFile` |
| `perf-summary.ps1` | SatsaviDB vs SQLite comparison report | none | `perf-results/bench-<stamp>.{log,csv,summary.csv,report.md}` |
| `scale-qualification.ps1` | Harness `--scale` profile | `file-performance` (`smoke`) | `perf-results/scale/<profile>-*.json` |
| `powercut-campaign.ps1` | Local kill-based power-cut protocol smoke | `durability` | temp working directory |
| `docker-powercut-campaign.ps1` | Privileged container device-loss campaign | `ext4-device-loss`, `linux-device-loss` | `artifacts/powercut/` by default |
| `new-device-loss-manifest.ps1` | Builds an evidence manifest from campaign output | `ext4-device-loss`, `linux-device-loss` | `<EvidenceDirectory>/manifest.json` |
| `validate-powerloss-evidence.ps1` | Validates an evidence manifest | `ext4-device-loss`, `linux-device-loss` (simulated); release gate (`-RequirePhysical`) | console only |
| `package-smoke.ps1` | Pack, inspect, run package-only consumer | `package-contract` | `artifacts/package-smoke/packages/` |
| `native-cli-smoke.ps1` | NativeAOT publish and CLI smoke | `native-cli` | `artifacts/native/<rid>/` |
| `release-candidate-gate.ps1` | Composes the gates above | `release-candidate` (manual) | console only |

`artifacts/`, `perf-results/`, `traces/`, and `TestResults/` are git-ignored
by the root `.gitignore`, so evidence is never committed.

## Conventions shared by the scripts

- Run from the repository root. Most scripts pass relative paths such as
  `tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj` to `dotnet`. Exceptions that
  resolve the root from `$PSScriptRoot`: `package-smoke.ps1`,
  `native-cli-smoke.ps1`, `docker-powercut-campaign.ps1`, and the probe path in
  `powercut-campaign.ps1`.
- `-Configuration` defaults to `Release`.
- `-NoBuild` skips the script's own build. Builds use `--no-restore`, so run
  `dotnet restore SatsaviDB.slnx` first.
- Scripts set `$ErrorActionPreference = "Stop"` and exit with the failing
  `dotnet` exit code; "passed" lines are printed with `Write-Host`.
- Requires PowerShell 7 (`pwsh`); CI uses `shell: pwsh`.

## Other tools

| Tool | Usage | Purpose |
| --- | --- | --- |
| `tools/SatsaviDB.MultiProcessProbe` | `dotnet <dll> <mode> <dbPath> [args]` | Child process for multi-process tests and power-cut workloads |
| `tools/SatsaviDB.FixtureGenerator` | `dotnet run --project tools/SatsaviDB.FixtureGenerator -- <destination.satsavi>` | Writes the v1 compatibility fixture (`fixture_rows`, WAL, truncate checkpoint) |
| `tools/SatsaviDB.LinqAudit` | `dotnet run --project tools/SatsaviDB.LinqAudit -- <repo-root> <output.md>` | Roslyn report of `System.Linq.Enumerable` call sites in `src`, `tests`, `benchmarks`, `tools` |
| `tools/SatsaviDB.ListAudit` | `dotnet run --project tools/SatsaviDB.ListAudit -- <repo-root> <output.md>` | Roslyn report of `List<T>` references and allocations in the same roots |

All three are in `SatsaviDB.slnx`, so the release build compiles them. The two
audit tools compile against the Roslyn assemblies shipped with the SDK
(`$(MSBuildSDKsPath)/../Roslyn/bincore`, property `SdkRoslynDirectory`); a
`RequireSdkRoslyn` target fails the build with a clear message if an SDK
layout lacks them. This avoids a new NuGet dependency. No CI job runs the
tools themselves.

## Open issues

- The `production-gates` workflow is disabled on GitHub (state
  `disabled_manually`; last run 2026-07-18). Pushes and pull requests currently
  run no gates. See [ci.md](ci.md).
- `power-loss-qualification` is active but manual only, and `gh run list` shows
  no runs.
- No CI job runs `perf-summary.ps1`; `durability-gate.ps1` and the full
  `release-candidate-gate.ps1` run only on manual dispatch.
- The fixture and manifest gaps listed in [../testing.md](../testing.md#known-gaps)
  make the full-suite step of the `durability` job and `release-candidate-gate.ps1`
  fail on a clean checkout. Unverified: not run here.
