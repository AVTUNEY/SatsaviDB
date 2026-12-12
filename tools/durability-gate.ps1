param(
    [string]$Configuration = "Release",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"

if (-not $NoBuild) {
    dotnet build "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$filter = "FullyQualifiedName~FaultInjectingVfsTests|FullyQualifiedName~PagerCrashInjectionTests|FullyQualifiedName~PagerCrashRecoveryTests|FullyQualifiedName~WalCrashRecoveryTests|FullyQualifiedName~WalIoFaultTests|FullyQualifiedName~StorageRecoveryTests|FullyQualifiedName~RollbackJournalDurabilityTests|FullyQualifiedName~JournalPlaybackDurabilityTests|FullyQualifiedName~HardKill_AfterAcknowledgedCommits|FullyQualifiedName~MultiDatabaseCommitRecoveryTests|FullyQualifiedName~IndexKeyOrderUpgradeCrashTests|FullyQualifiedName~RTreeCrashRecoveryTests"

dotnet test "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-build `
    --filter $filter --logger "console;verbosity=minimal"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Durability fault-injection gate passed."
