param(
    [string]$Configuration = "Release",
    [int]$Rows = 2000,
    [int]$Iterations = 3,
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"

if (-not $NoBuild) {
    dotnet build "SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$output = & dotnet run --project "SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" `
    -c $Configuration --no-build -- `
    --rows $Rows --iterations $Iterations --warmup 1 --runs 2 `
    --scenario "indexed_point,batched_commit,checkpoint" `
    --storage file --journal wal --no-sqlite --instrument-vfs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$headers = "engine,category,scenario,run,iterations,rows,total_ms,avg_ms,p95_ms,p99_ms,rows_per_sec,allocated_bytes,gen0,gen1,gen2,vfs_read_calls,vfs_write_calls,vfs_sync_calls,vfs_full_sync_calls,vfs_bytes_read,vfs_bytes_written,vfs_max_file_size".Split(',')
$rowsData = @($output | Where-Object { $_ -match '^satsavi,' } | ConvertFrom-Csv -Header $headers)
if ($rowsData.Count -eq 0) { throw "Benchmark produced no SatsaviDB rows." }

$limits = @{
    indexed_point = 50.0
    batched_commit = 2000.0
    checkpoint = 2000.0
}
$failures = @()
foreach ($row in $rowsData) {
    $p99 = [double]::Parse($row.p99_ms, [Globalization.CultureInfo]::InvariantCulture)
    if ($limits.ContainsKey($row.scenario) -and $p99 -gt $limits[$row.scenario]) {
        $failures += "$($row.scenario) p99 ${p99}ms exceeds $($limits[$row.scenario])ms"
    }
    $maxFile = [long]::Parse($row.vfs_max_file_size, [Globalization.CultureInfo]::InvariantCulture)
    if ($maxFile -gt 67108864) {
        $failures += "$($row.scenario) observed file size $maxFile bytes exceeds 64 MiB"
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Error $_ }
    exit 1
}

Write-Host "Production benchmark gate passed for $($rowsData.Count) measurements."
