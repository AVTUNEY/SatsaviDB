# Release-candidate gate and packaging smokes

## `tools/release-candidate-gate.ps1`

Composes the automated gates in order. Each step is wrapped in `Invoke-Gate`,
which throws `"<Name> failed with exit code <n>."` on a non-zero exit.

| Parameter | Default | Meaning |
| --- | --- | --- |
| `-Configuration` | `Release` | Passed to every step |
| `-HardeningSeeds` | `5` | `hardening-campaign.ps1 -Seeds` |
| `-HardeningIterations` | `2000` | `-DifferentialIterations` and `-TransactionSteps` |
| `-HardeningSemanticIterations` | `10000` | `-SemanticIterations` |
| `-SoakMinutes` | `0` | Runs `storage-soak.ps1` when > 0 |
| `-PhysicalEvidenceManifest` | empty | Runs `validate-powerloss-evidence.ps1 -RequirePhysical` when set |
| `-SkipTiming` | off | Passed to `production-benchmark-gate.ps1` |
| `-TimingProfile` | `Strict` | Passed to `production-benchmark-gate.ps1` when timing is not skipped |
| `-NoBuild` | off | Skip the solution build |

Steps:

| # | Gate name | Command |
| --- | --- | --- |
| 1 | Release build (unless `-NoBuild`) | `dotnet build SatsaviDB.slnx -c <cfg> --no-restore` |
| 2 | Complete test suite | `dotnet test tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj --no-build` |
| 3 | NuGet package contract | `package-smoke.ps1 -NoRestore` |
| 4 | Host NativeAOT CLI | `native-cli-smoke.ps1 -NoRestore` |
| 5 | Durability fault injection | `durability-gate.ps1 -NoBuild` |
| 6 | Randomized correctness | `hardening-campaign.ps1 -NoBuild` |
| 7 | Production performance | `production-benchmark-gate.ps1 -NoBuild` with `-SkipTiming` or `-TimingProfile <p>` |
| 8 | Storage soak (optional) | `storage-soak.ps1 -NoBuild -DurationMinutes <n>` |
| 9 | Physical power-loss evidence (optional) | `validate-powerloss-evidence.ps1 -RequirePhysical` |

Local run on 2026-12-12 (macOS arm64, `-SkipTiming`): every step passed in
about 3 minutes, including 1725/1725 tests.

Pass: all steps succeed; prints `Release-candidate automated gates passed.`
Without `-PhysicalEvidenceManifest` it warns that physical power-loss
qualification remains pending.

Run from the repository root after `dotnet restore SatsaviDB.slnx`. Runtime is
the sum of the steps. CI runs it only in the `release-candidate` job (manual
dispatch with `release_candidate: true`, `-SkipTiming`); otherwise the
`production-gates` workflow runs the same steps as separate jobs (see
[ci.md](ci.md)).

## `tools/package-smoke.ps1`

| Parameter | Default |
| --- | --- |
| `-Configuration` | `Release` |
| `-PackageVersion` | `1.0.0-preview.1` |
| `-NoRestore` | off (passed to `dotnet pack` only) |

1. `dotnet pack src/SatsaviDB/SatsaviDB.csproj -p:PackageVersion=<v>` into
   `artifacts/package-smoke/packages/`.
2. Opens `SatsaviDB.<v>.nupkg` and requires `README.md` and
   `lib/net10.0/SatsaviDB.dll`. The package has no `SatsaviDB.xml`
   IntelliSense file: XML documentation generation is off (ADR-0001) and the
   API reference is `docs/public-api/`.
3. Restores and runs `tests/SatsaviDB.PackageConsumer` with
   `-p:SatsaviPackageSource=<dir> -p:SatsaviPackageVersion=<v>` and
   `-p:RestorePackagesPath=artifacts/package-smoke/consumer-packages`. Both
   output folders are deleted first, so a package with the same version left in
   the global NuGet cache is never reused. The consumer
   project fails to restore without `SatsaviPackageSource` (target
   `RequirePackageSource`), so it never builds against the project reference.
   The consumer creates, writes, reopens, and reads a database in a temp folder.

Pass: prints `Package contents and package-only consumer gate passed.`
CI: `package-contract` job (ubuntu, 15 minutes, `-NoRestore` after
`dotnet restore SatsaviDB.slnx`).

## `tools/native-cli-smoke.ps1`

| Parameter | Default |
| --- | --- |
| `-Configuration` | `Release` |
| `-RuntimeIdentifier` | host RID: `win`, `osx`, or `linux` plus `x64` or `arm64` |
| `-NoRestore` | off |

1. `dotnet publish src/SatsaviDB.Console/SatsaviDB.Console.csproj -r <rid>
   --self-contained true` into `artifacts/native/<rid>/`.
2. Requires the executable `satsavi` (`satsavi.exe` on Windows).
3. `satsavi --version` must match `1.0.0-preview.1`.
4. `--batch <db> -e "CREATE TABLE ..." -e "INSERT ..."`, then
   `--list --no-header <db> -e "SELECT ..."` must print exactly `42|native-aot`.
5. Deletes `native-smoke.satsavi` in `finally`.

Pass: prints `NativeAOT CLI smoke passed for <rid>.` CI: `native-cli` job on
ubuntu, macOS, and Windows (20 minutes each).

The expected version string is hard-coded in the script, matching
`VersionPrefix`/`VersionSuffix` in `src/SatsaviDB.Console/SatsaviDB.Console.csproj`
and `src/SatsaviDB/SatsaviDB.csproj`. Bumping the version requires editing
`native-cli-smoke.ps1` and the `package-smoke.ps1` default, and the
`SatsaviPackageVersion` default in `tests/SatsaviDB.PackageConsumer`.
