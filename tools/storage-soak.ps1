param(
    [int]$DurationMinutes = 60,
    [string]$Configuration = "Release",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($DurationMinutes -lt 1) { throw "DurationMinutes must be at least 1." }

if (-not $NoBuild) {
    dotnet build "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$deadline = [DateTime]::UtcNow.AddMinutes($DurationMinutes)
$iteration = 0
$filter = "FullyQualifiedName~SeededProcesses_WritersReadersAndCheckpointsPreserveEveryCommit|FullyQualifiedName~SeededHardKillCampaign_AlwaysReopensWithIntegrity|FullyQualifiedName~HardKill_AfterAcknowledgedCommits|FullyQualifiedName~SustainedWalStress_MultipleConnectionsPreserveAllCommits|FullyQualifiedName~SeededWriterSchedules_PreserveEveryAcknowledgedCommit|FullyQualifiedName~FaultInjectingVfsTests|FullyQualifiedName~WalIoFaultTests|FullyQualifiedName~WalCrashRecoveryTests|FullyQualifiedName~WalIndexFileTests|FullyQualifiedName~WalBackpressure|FullyQualifiedName~CheckpointModes"

while ([DateTime]::UtcNow -lt $deadline) {
    $iteration++
    Write-Host "Storage soak iteration $iteration"
    dotnet test "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-build `
        --filter $filter --logger "console;verbosity=minimal"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Storage soak passed $iteration iterations over $DurationMinutes minute(s)."
