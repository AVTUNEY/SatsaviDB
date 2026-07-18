param(
    [string]$Configuration = "Release",
    [int]$Seeds = 10,
    [int]$DifferentialIterations = 10000,
    [int]$TransactionSteps = 10000,
    [int]$BaseSeed = 731993,
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($Seeds -lt 1) { throw "Seeds must be at least 1." }
if ($DifferentialIterations -lt 1) { throw "DifferentialIterations must be at least 1." }
if ($TransactionSteps -lt 1) { throw "TransactionSteps must be at least 1." }

if (-not $NoBuild) {
    dotnet build "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$originalDifferentialSeed = $env:SATSAVI_DIFFERENTIAL_SEED
$originalDifferentialIterations = $env:SATSAVI_DIFFERENTIAL_ITERATIONS
$originalTransactionSeed = $env:SATSAVI_TRANSACTION_SEED
$originalTransactionSteps = $env:SATSAVI_TRANSACTION_STEPS

try {
    for ($index = 0; $index -lt $Seeds; $index++) {
        $seed = $BaseSeed + $index
        $env:SATSAVI_DIFFERENTIAL_SEED = "$seed"
        $env:SATSAVI_DIFFERENTIAL_ITERATIONS = "$DifferentialIterations"
        $env:SATSAVI_TRANSACTION_SEED = "$seed"
        $env:SATSAVI_TRANSACTION_STEPS = "$TransactionSteps"

        Write-Host "Hardening seed $seed ($($index + 1)/$Seeds)"
        dotnet test "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-build `
            --filter "FullyQualifiedName~GeneratedMutationAndQueryCampaign_MatchesSqlite|FullyQualifiedName~RandomizedTransactions_MatchReferenceModel" `
            --logger "console;verbosity=minimal"
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}
finally {
    $env:SATSAVI_DIFFERENTIAL_SEED = $originalDifferentialSeed
    $env:SATSAVI_DIFFERENTIAL_ITERATIONS = $originalDifferentialIterations
    $env:SATSAVI_TRANSACTION_SEED = $originalTransactionSeed
    $env:SATSAVI_TRANSACTION_STEPS = $originalTransactionSteps
}

$totalDifferential = $Seeds * $DifferentialIterations
$totalTransactions = $Seeds * $TransactionSteps
Write-Host "Hardening campaign passed: $totalDifferential differential iterations and $totalTransactions transaction-model steps."
