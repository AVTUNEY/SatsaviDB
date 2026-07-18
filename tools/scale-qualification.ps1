param(
    [ValidateSet("smoke", "million", "ten-million")]
    [string]$Profile = "million",
    [string]$Configuration = "Release",
    [string]$OutputDirectory = "perf-results/scale",
    [ValidateRange(1, 1000000)]
    [int]$CachePages = 8000,
    [ValidateRange(1, 1000000)]
    [int]$ReaderCachePages = 500,
    [switch]$ReadersOnly,
    [switch]$SortOnly,
    [switch]$ScanOnly,
    [switch]$OpenOnly,
    [ValidateRange(1, 10000)]
    [int]$OpenOperations = 100,
    [string]$Database,
    [switch]$KeepDatabase,
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"

$rows = switch ($Profile) {
    "smoke" { 10000 }
    "million" { 1000000 }
    "ten-million" { 10000000 }
}

if (-not $NoBuild) {
    dotnet build "benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" `
        -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputDirectory)
[System.IO.Directory]::CreateDirectory($resolvedOutput) | Out-Null
$runDirectory = Join-Path $resolvedOutput "$Profile-database"
$reportPath = Join-Path $resolvedOutput $(if ($ReadersOnly) {
    "$Profile-reader-results.json"
} elseif ($SortOnly) {
    "$Profile-sort-results.json"
} elseif ($ScanOnly) {
    "$Profile-scan-results.json"
} elseif ($OpenOnly) {
    "$Profile-open-results.json"
} else {
    "$Profile-results.json"
})

$scaleArgs = @(
    "run", "--project", "benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj",
    "-c", $Configuration, "--no-build", "--", "--scale",
    "--rows", $rows, "--cache-pages", $CachePages,
    "--reader-cache-pages", $ReaderCachePages,
    "--open-operations", $OpenOperations,
    "--output", $reportPath
)
if ($ReadersOnly -or $SortOnly -or $ScanOnly -or $OpenOnly) {
    if ([string]::IsNullOrWhiteSpace($Database)) {
        throw "Read-only qualification modes require -Database <existing-path>."
    }
    if (([int]$ReadersOnly.IsPresent + [int]$SortOnly.IsPresent + [int]$ScanOnly.IsPresent + [int]$OpenOnly.IsPresent) -gt 1) {
        throw "Read-only qualification modes cannot be combined."
    }
    $modeArgument = if ($ReadersOnly) { "--readers-only" } elseif ($SortOnly) { "--sort-only" } elseif ($ScanOnly) { "--scan-only" } else { "--open-only" }
    $scaleArgs += @($modeArgument, "--database", [System.IO.Path]::GetFullPath($Database))
} else {
    $scaleArgs += @("--directory", $runDirectory)
    if ($KeepDatabase) { $scaleArgs += "--keep-database" }
}

& dotnet @scaleArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$report = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
if ($report.Status -ne "passed") { throw "Scale qualification did not pass." }
if ([long]$report.Rows -ne $rows) { throw "Scale report row count does not match the selected profile." }
$minimumMeasurements = if ($ScanOnly) { 3 } elseif ($ReadersOnly -or $SortOnly -or $OpenOnly) { 1 } else { 14 }
if (@($report.Measurements).Count -lt $minimumMeasurements) {
    throw "Scale report is missing required measurements."
}

Write-Host "Scale qualification passed: profile=$Profile rows=$rows report=$reportPath"
