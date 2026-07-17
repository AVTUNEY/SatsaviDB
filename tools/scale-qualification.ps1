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
    dotnet build "SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" `
        -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$resolvedOutput = [System.IO.Path]::GetFullPath($OutputDirectory)
[System.IO.Directory]::CreateDirectory($resolvedOutput) | Out-Null
$runDirectory = Join-Path $resolvedOutput "$Profile-database"
$reportPath = Join-Path $resolvedOutput $(if ($ReadersOnly) {
    "$Profile-reader-results.json"
} else {
    "$Profile-results.json"
})

$scaleArgs = @(
    "run", "--project", "SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj",
    "-c", $Configuration, "--no-build", "--", "--scale",
    "--rows", $rows, "--cache-pages", $CachePages,
    "--reader-cache-pages", $ReaderCachePages,
    "--output", $reportPath
)
if ($ReadersOnly) {
    if ([string]::IsNullOrWhiteSpace($Database)) {
        throw "-ReadersOnly requires -Database <existing-path>."
    }
    $scaleArgs += @("--readers-only", "--database", [System.IO.Path]::GetFullPath($Database))
} else {
    $scaleArgs += @("--directory", $runDirectory)
    if ($KeepDatabase) { $scaleArgs += "--keep-database" }
}

& dotnet @scaleArgs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$report = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
if ($report.Status -ne "passed") { throw "Scale qualification did not pass." }
if ([long]$report.Rows -ne $rows) { throw "Scale report row count does not match the selected profile." }
$minimumMeasurements = if ($ReadersOnly) { 1 } else { 14 }
if (@($report.Measurements).Count -lt $minimumMeasurements) {
    throw "Scale report is missing required measurements."
}

Write-Host "Scale qualification passed: profile=$Profile rows=$rows report=$reportPath"
