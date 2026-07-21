param(
    [string]$Configuration = "Release",
    [int]$Seeds = 10,
    [int]$DifferentialIterations = 10000,
    [int]$SemanticIterations = 10000,
    [int]$TransactionSteps = 10000,
    [int]$BaseSeed = 731993,
    [string]$ArtifactDirectory = "",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($Seeds -lt 1) { throw "Seeds must be at least 1." }
if ($DifferentialIterations -lt 1) { throw "DifferentialIterations must be at least 1." }
if ($SemanticIterations -lt 1) { throw "SemanticIterations must be at least 1." }
if ($TransactionSteps -lt 1) { throw "TransactionSteps must be at least 1." }

$campaignStartedUtc = [DateTime]::UtcNow
$artifactPath = $null
if (-not [string]::IsNullOrWhiteSpace($ArtifactDirectory)) {
    $artifactPath = if ([System.IO.Path]::IsPathRooted($ArtifactDirectory)) {
        [System.IO.Path]::GetFullPath($ArtifactDirectory)
    }
    else {
        [System.IO.Path]::GetFullPath((Join-Path (Get-Location) $ArtifactDirectory))
    }
    New-Item -ItemType Directory -Path $artifactPath -Force | Out-Null
}

if (-not $NoBuild) {
    dotnet build "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$originalDifferentialSeed = $env:SATSAVI_DIFFERENTIAL_SEED
$originalDifferentialIterations = $env:SATSAVI_DIFFERENTIAL_ITERATIONS
$originalSemanticSeed = $env:SATSAVI_SEMANTIC_SEED
$originalSemanticIterations = $env:SATSAVI_SEMANTIC_ITERATIONS
$originalTransactionSeed = $env:SATSAVI_TRANSACTION_SEED
$originalTransactionSteps = $env:SATSAVI_TRANSACTION_STEPS

try {
    for ($index = 0; $index -lt $Seeds; $index++) {
        $seed = $BaseSeed + $index
        $env:SATSAVI_DIFFERENTIAL_SEED = "$seed"
        $env:SATSAVI_DIFFERENTIAL_ITERATIONS = "$DifferentialIterations"
        $env:SATSAVI_SEMANTIC_SEED = "$seed"
        $env:SATSAVI_SEMANTIC_ITERATIONS = "$SemanticIterations"
        $env:SATSAVI_TRANSACTION_SEED = "$seed"
        $env:SATSAVI_TRANSACTION_STEPS = "$TransactionSteps"

        Write-Host "Hardening seed $seed ($($index + 1)/$Seeds)"
        $testArguments = @(
            "test",
            "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj",
            "-c", $Configuration,
            "--no-build",
            "--filter", "FullyQualifiedName~GeneratedMutationAndQueryCampaign_MatchesSqlite|FullyQualifiedName~GeneratedNullAggregateAndJoinQueries_MatchSqlite|FullyQualifiedName~RandomizedTransactions_MatchReferenceModel",
            "--logger", "console;verbosity=minimal"
        )
        if ($null -ne $artifactPath) {
            $testArguments += @(
                "--results-directory", $artifactPath,
                "--logger", "trx;LogFileName=seed-$seed.trx"
            )
            & dotnet @testArguments 2>&1 |
                Tee-Object -FilePath (Join-Path $artifactPath "seed-$seed.log")
        }
        else {
            & dotnet @testArguments
        }
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
}
finally {
    $env:SATSAVI_DIFFERENTIAL_SEED = $originalDifferentialSeed
    $env:SATSAVI_DIFFERENTIAL_ITERATIONS = $originalDifferentialIterations
    $env:SATSAVI_SEMANTIC_SEED = $originalSemanticSeed
    $env:SATSAVI_SEMANTIC_ITERATIONS = $originalSemanticIterations
    $env:SATSAVI_TRANSACTION_SEED = $originalTransactionSeed
    $env:SATSAVI_TRANSACTION_STEPS = $originalTransactionSteps
}

$totalDifferential = $Seeds * $DifferentialIterations
$totalSemantic = $Seeds * $SemanticIterations
$totalTransactions = $Seeds * $TransactionSteps
Write-Host "Hardening campaign passed: $totalDifferential mutation/query differential iterations, $totalSemantic semantic differential iterations, and $totalTransactions transaction-model steps."

if ($null -ne $artifactPath) {
    $gitCommit = (& git rev-parse HEAD 2>$null)
    $gitStatus = @(& git status --porcelain=v1 2>$null)
    $summary = [ordered]@{
        Result = "Passed"
        StartedUtc = $campaignStartedUtc.ToString("O")
        CompletedUtc = [DateTime]::UtcNow.ToString("O")
        Configuration = $Configuration
        BaseSeed = $BaseSeed
        Seeds = $Seeds
        DifferentialIterationsPerSeed = $DifferentialIterations
        SemanticIterationsPerSeed = $SemanticIterations
        TransactionStepsPerSeed = $TransactionSteps
        TotalDifferentialIterations = $totalDifferential
        TotalSemanticIterations = $totalSemantic
        TotalTransactionSteps = $totalTransactions
        GitCommit = "$gitCommit"
        WorkingTreeClean = ($gitStatus.Count -eq 0)
        WorkingTreeStatus = $gitStatus
        NullableWindowPartitionGeneratorIncluded = $true
    }
    $summary | ConvertTo-Json -Depth 4 |
        Set-Content -Path (Join-Path $artifactPath "qualification-summary.json") -Encoding utf8

    Get-ChildItem -Path $artifactPath -File |
        Where-Object { $_.Name -ne "SHA256SUMS.txt" -and $_.Name -notlike "runner.*.log" } |
        Get-FileHash -Algorithm SHA256 |
        ForEach-Object { "$($_.Hash.ToLowerInvariant())  $([System.IO.Path]::GetFileName($_.Path))" } |
        Set-Content -Path (Join-Path $artifactPath "SHA256SUMS.txt") -Encoding ascii

    Write-Host "Qualification artifacts: $artifactPath"
}
