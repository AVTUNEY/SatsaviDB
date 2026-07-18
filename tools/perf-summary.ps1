param(
    [int]$Rows = 10000,
    [int]$Iterations = 10,
    [int]$Warmup = 2,
    [int]$Runs = 5,
    [string]$Scenario = "all",
    [string]$Configuration = "Release",
    [string]$OutputDir = "perf-results",
    [string]$Storage = "memory",
    [string]$Journal = "rollback",
    [Nullable[int]]$CacheSize = $null,
    [switch]$InstrumentVfs,
    [switch]$NoBuild,
    [string]$InputCsv = ""
)

$ErrorActionPreference = "Stop"

function Convert-ToNumber($value) {
    if ($null -eq $value -or $value -eq "") {
        return 0.0
    }

    return [double]::Parse($value, [System.Globalization.CultureInfo]::InvariantCulture)
}

function Format-Ratio($value) {
    return ([math]::Round($value, 2)).ToString("0.00", [System.Globalization.CultureInfo]::InvariantCulture)
}

function Format-Ms($value) {
    return ([math]::Round($value, 4)).ToString("0.0000", [System.Globalization.CultureInfo]::InvariantCulture)
}

function Format-Bytes($value) {
    return ([math]::Round($value, 0)).ToString("0", [System.Globalization.CultureInfo]::InvariantCulture)
}

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir | Out-Null
}

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$rawLogPath = Join-Path $OutputDir "bench-$stamp.log"
$csvPath = Join-Path $OutputDir "bench-$stamp.csv"
$summaryCsvPath = Join-Path $OutputDir "bench-$stamp.summary.csv"
$reportPath = Join-Path $OutputDir "bench-$stamp.report.md"

$headers = @(
    "engine",
    "category",
    "scenario",
    "run",
    "iterations",
    "rows",
    "total_ms",
    "avg_ms",
    "p95_ms",
    "p99_ms",
    "rows_per_sec",
    "allocated_bytes",
    "gen0",
    "gen1",
    "gen2",
    "vfs_read_calls",
    "vfs_write_calls",
    "vfs_sync_calls",
    "vfs_full_sync_calls",
    "vfs_bytes_read",
    "vfs_bytes_written",
    "vfs_max_file_size"
)

if ($InputCsv -ne "") {
    $csvPath = $InputCsv
    $rawLogPath = ""
}
else {
    if (-not $NoBuild) {
        dotnet build "benchmarks\SatsaviDB.Benchmarks\SatsaviDB.Benchmarks.csproj" -c $Configuration --no-restore -v minimal
    }

    $args = @(
        "run",
        "--project", "benchmarks\SatsaviDB.Benchmarks\SatsaviDB.Benchmarks.csproj",
        "-c", $Configuration,
        "--no-build",
        "--",
        "--rows", $Rows.ToString([System.Globalization.CultureInfo]::InvariantCulture),
        "--iterations", $Iterations.ToString([System.Globalization.CultureInfo]::InvariantCulture),
        "--warmup", $Warmup.ToString([System.Globalization.CultureInfo]::InvariantCulture),
        "--runs", $Runs.ToString([System.Globalization.CultureInfo]::InvariantCulture),
        "--scenario", $Scenario,
        "--storage", $Storage,
        "--journal", $Journal,
        "--sqlite"
    )
    if ($InstrumentVfs) {
        $args += "--instrument-vfs"
    }
    if ($null -ne $CacheSize) {
        $args += @("--cache-size", $CacheSize.ToString([System.Globalization.CultureInfo]::InvariantCulture))
    }

    $output = & dotnet @args
    $output | Set-Content -Path $rawLogPath
    $output |
        Where-Object { $_ -match "^(engine,|satsavi,|sqlite,)" } |
        Set-Content -Path $csvPath
}

$csvLines = Get-Content $csvPath | Where-Object { $_ -match "^(satsavi|sqlite)," }
if (-not $csvLines) {
    throw "No benchmark data rows found in $csvPath."
}

$rowsData = $csvLines | ConvertFrom-Csv -Header $headers
$summary = foreach ($group in ($rowsData | Group-Object scenario)) {
    $satsavi = @($group.Group | Where-Object { $_.engine -eq "satsavi" })
    $sqlite = @($group.Group | Where-Object { $_.engine -eq "sqlite" })
    if ($satsavi.Count -eq 0 -or $sqlite.Count -eq 0) {
        continue
    }

    $satsaviAvgMs = ($satsavi | ForEach-Object { Convert-ToNumber $_.avg_ms } | Measure-Object -Average).Average
    $sqliteAvgMs = ($sqlite | ForEach-Object { Convert-ToNumber $_.avg_ms } | Measure-Object -Average).Average
    $satsaviP95Ms = ($satsavi | ForEach-Object { Convert-ToNumber $_.p95_ms } | Measure-Object -Average).Average
    $sqliteP95Ms = ($sqlite | ForEach-Object { Convert-ToNumber $_.p95_ms } | Measure-Object -Average).Average
    $satsaviP99Ms = ($satsavi | ForEach-Object { Convert-ToNumber $_.p99_ms } | Measure-Object -Average).Average
    $sqliteP99Ms = ($sqlite | ForEach-Object { Convert-ToNumber $_.p99_ms } | Measure-Object -Average).Average
    $satsaviAlloc = ($satsavi | ForEach-Object { Convert-ToNumber $_.allocated_bytes } | Measure-Object -Average).Average
    $sqliteAlloc = ($sqlite | ForEach-Object { Convert-ToNumber $_.allocated_bytes } | Measure-Object -Average).Average
    $satsaviRows = ($satsavi | ForEach-Object { Convert-ToNumber $_.rows } | Measure-Object -Average).Average

    [pscustomobject]@{
        category = $satsavi[0].category
        scenario = $group.Name
        rows = [math]::Round($satsaviRows, 0)
        satsavi_ms = $satsaviAvgMs
        sqlite_ms = $sqliteAvgMs
        satsavi_p95_ms = $satsaviP95Ms
        sqlite_p95_ms = $sqliteP95Ms
        satsavi_p99_ms = $satsaviP99Ms
        sqlite_p99_ms = $sqliteP99Ms
        speed_ratio = if ($sqliteAvgMs -eq 0) { 0 } else { $satsaviAvgMs / $sqliteAvgMs }
        satsavi_alloc = $satsaviAlloc
        sqlite_alloc = $sqliteAlloc
        alloc_ratio = if ($sqliteAlloc -eq 0) { 0 } else { $satsaviAlloc / $sqliteAlloc }
    }
}

$summary |
    Sort-Object speed_ratio -Descending |
    Export-Csv -NoTypeInformation -Path $summaryCsvPath

$wins = @($summary | Where-Object { $_.speed_ratio -lt 0.95 } | Sort-Object speed_ratio)
$losses = @($summary | Where-Object { $_.speed_ratio -gt 1.05 } | Sort-Object speed_ratio -Descending)
$near = @($summary | Where-Object { $_.speed_ratio -ge 0.95 -and $_.speed_ratio -le 1.05 } | Sort-Object scenario)
$allocWins = @($summary | Where-Object { $_.alloc_ratio -lt 0.75 } | Sort-Object alloc_ratio)
$allocLosses = @($summary | Where-Object { $_.alloc_ratio -gt 1.05 } | Sort-Object alloc_ratio -Descending)

function Add-ScenarioTable($builder, $title, $items, $limit) {
    [void]$builder.AppendLine("")
    [void]$builder.AppendLine("## $title")
    [void]$builder.AppendLine("")
    if ($items.Count -eq 0) {
        [void]$builder.AppendLine("No scenarios.")
        return
    }

    [void]$builder.AppendLine("| Scenario | Category | Satsavi ms | SQLite ms | Satsavi p95 | SQLite p95 | Satsavi p99 | SQLite p99 | Speed ratio | Satsavi alloc | SQLite alloc | Alloc ratio |")
    [void]$builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    foreach ($item in ($items | Select-Object -First $limit)) {
        [void]$builder.AppendLine("| ``$($item.scenario)`` | $($item.category) | $(Format-Ms $item.satsavi_ms) | $(Format-Ms $item.sqlite_ms) | $(Format-Ms $item.satsavi_p95_ms) | $(Format-Ms $item.sqlite_p95_ms) | $(Format-Ms $item.satsavi_p99_ms) | $(Format-Ms $item.sqlite_p99_ms) | $(Format-Ratio $item.speed_ratio)x | $(Format-Bytes $item.satsavi_alloc) | $(Format-Bytes $item.sqlite_alloc) | $(Format-Ratio $item.alloc_ratio)x |")
    }
}

$report = [System.Text.StringBuilder]::new()
[void]$report.AppendLine("# SatsaviDB Benchmark Summary")
[void]$report.AppendLine("")
[void]$report.AppendLine("- Generated: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss")")
[void]$report.AppendLine("- Rows: $Rows")
[void]$report.AppendLine("- Iterations: $Iterations")
[void]$report.AppendLine("- Warmup: $Warmup")
[void]$report.AppendLine("- Runs: $Runs")
[void]$report.AppendLine("- Scenario filter: $Scenario")
[void]$report.AppendLine("- Storage: $Storage")
[void]$report.AppendLine("- Journal: $Journal")
[void]$report.AppendLine("- Cache size: $(if ($null -eq $CacheSize) { 'default' } else { $CacheSize })")
[void]$report.AppendLine("- Instrument VFS: $InstrumentVfs")
if ($rawLogPath -ne "") {
    [void]$report.AppendLine("- Raw log: ``$rawLogPath``")
}
[void]$report.AppendLine("- Raw CSV: ``$csvPath``")
[void]$report.AppendLine("- Summary CSV: ``$summaryCsvPath``")

Add-ScenarioTable $report "CPU Losses" $losses 15
Add-ScenarioTable $report "CPU Wins" $wins 20
Add-ScenarioTable $report "Near Parity" $near 20
Add-ScenarioTable $report "Allocation Losses" $allocLosses 15
Add-ScenarioTable $report "Allocation Wins" $allocWins 20

[void]$report.AppendLine("")
[void]$report.AppendLine("## Suggested Priority")
[void]$report.AppendLine("")
if ($losses.Count -eq 0) {
    [void]$report.AppendLine("No CPU losses above the 1.05x threshold.")
}
else {
    foreach ($item in ($losses | Select-Object -First 5)) {
        [void]$report.AppendLine("- ``$($item.scenario)``: $(Format-Ratio $item.speed_ratio)x slower, alloc ratio $(Format-Ratio $item.alloc_ratio)x.")
    }
}

$report.ToString() | Set-Content -Path $reportPath

Write-Host "Wrote raw CSV: $csvPath"
Write-Host "Wrote summary CSV: $summaryCsvPath"
Write-Host "Wrote report: $reportPath"
Write-Host ""
Write-Host "Top CPU losses:"
$losses |
    Select-Object -First 10 @{Name="scenario";Expression={$_.scenario}},
        @{Name="satsavi_ms";Expression={Format-Ms $_.satsavi_ms}},
        @{Name="sqlite_ms";Expression={Format-Ms $_.sqlite_ms}},
        @{Name="speed_ratio";Expression={(Format-Ratio $_.speed_ratio) + "x"}},
        @{Name="alloc_ratio";Expression={(Format-Ratio $_.alloc_ratio) + "x"}} |
    Format-Table -AutoSize

Write-Host "Top CPU wins:"
$wins |
    Select-Object -First 10 @{Name="scenario";Expression={$_.scenario}},
        @{Name="satsavi_ms";Expression={Format-Ms $_.satsavi_ms}},
        @{Name="sqlite_ms";Expression={Format-Ms $_.sqlite_ms}},
        @{Name="speed_ratio";Expression={(Format-Ratio $_.speed_ratio) + "x"}},
        @{Name="alloc_ratio";Expression={(Format-Ratio $_.alloc_ratio) + "x"}} |
    Format-Table -AutoSize
