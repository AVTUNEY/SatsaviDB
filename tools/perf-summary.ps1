param(
    [int]$Rows = 10000,
    [int]$Iterations = 10,
    [int]$Warmup = 32,
    [int]$MinimumWarmupMilliseconds = 500,
    [int]$MinimumSampleMilliseconds = 500,
    [int]$Runs = 7,
    [int]$DiscardRuns = 2,
    [string]$Scenario = "all",
    [string]$Configuration = "Release",
    [string]$OutputDir = "perf-results",
    [string]$Storage = "memory",
    [string]$Journal = "rollback",
    [ValidateSet("OFF", "NORMAL", "FULL", "EXTRA")]
    [string]$Synchronous = "FULL",
    [Nullable[int]]$CacheSize = $null,
    [switch]$InstrumentVfs,
    [switch]$NoBuild,
    [ValidateSet("none", "scenario", "sample")]
    [string]$IsolationMode = "scenario",
    [string]$InputCsv = "",
    [string]$BaselineCsv = "",
    [double]$RegressionThresholdPercent = 15.0,
    [switch]$FailOnRegression,
    [double]$StabilityThresholdPercent = 5.0,
    [switch]$FailOnUnstable,
    [bool]$ValidateRows = $true
)

$ErrorActionPreference = "Stop"
$invariant = [System.Globalization.CultureInfo]::InvariantCulture
$headers = @(
    "engine", "category", "scenario", "run", "iterations", "rows",
    "total_ms", "avg_ms", "p95_ms", "p99_ms", "rows_per_sec",
    "allocated_bytes", "gen0", "gen1", "gen2", "vfs_read_calls",
    "vfs_write_calls", "vfs_sync_calls", "vfs_full_sync_calls",
    "vfs_bytes_read", "vfs_bytes_written", "vfs_max_file_size",
    "validation_rows", "validation_checksum"
)

function Convert-ToNumber($value) {
    if ($null -eq $value -or $value -eq "") { return 0.0 }
    return [double]::Parse($value, $invariant)
}

function Convert-ToInt64($value) {
    if ($null -eq $value -or $value -eq "") { return [long]0 }
    return [long]::Parse($value.ToString(), $invariant)
}

function Test-TrueValue($value, [bool]$defaultValue = $true) {
    if ($null -eq $value -or $value -eq "") { return $defaultValue }
    $parsed = $false
    if ([bool]::TryParse($value.ToString(), [ref]$parsed)) { return $parsed }
    return $defaultValue
}

function Get-Median([double[]]$values) {
    if ($values.Count -eq 0) { return 0.0 }
    $ordered = @($values | Sort-Object)
    $middle = [int][math]::Floor($ordered.Count / 2)
    if (($ordered.Count % 2) -eq 1) { return [double]$ordered[$middle] }
    return ([double]$ordered[$middle - 1] + [double]$ordered[$middle]) / 2.0
}

function Get-MadPercent([double[]]$values, [double]$median) {
    if ($values.Count -eq 0 -or $median -eq 0) { return 0.0 }
    $deviations = @($values | ForEach-Object { [math]::Abs($_ - $median) })
    return (Get-Median $deviations) / [math]::Abs($median) * 100.0
}

function Get-DriftPercent([double[]]$values, [double]$median) {
    if ($values.Count -lt 2 -or $median -eq 0) { return 0.0 }
    $half = [int][math]::Floor($values.Count / 2)
    $first = Get-Median ([double[]]@($values | Select-Object -First $half))
    $last = Get-Median ([double[]]@($values | Select-Object -Last $half))
    return [math]::Abs($last - $first) / [math]::Abs($median) * 100.0
}

function Format-Ratio($value) {
    return ([math]::Round($value, 2)).ToString("0.00", $invariant)
}

function Format-Ms($value) {
    return ([math]::Round($value, 4)).ToString("0.0000", $invariant)
}

function Format-Bytes($value) {
    return ([math]::Round($value, 0)).ToString("0", $invariant)
}

function New-HarnessArgs(
    [string]$scenarioName,
    [int]$processRuns,
    [string]$engine
) {
    $arguments = @(
        "run", "--project", "benchmarks\SatsaviDB.Benchmarks\SatsaviDB.Benchmarks.csproj",
        "-c", $Configuration, "--no-build", "--",
        "--rows", $Rows.ToString($invariant),
        "--iterations", $Iterations.ToString($invariant),
        "--warmup", $Warmup.ToString($invariant),
        "--min-warmup-ms", $MinimumWarmupMilliseconds.ToString($invariant),
        "--min-sample-ms", $MinimumSampleMilliseconds.ToString($invariant),
        "--runs", $processRuns.ToString($invariant),
        "--scenario", $scenarioName,
        "--storage", $Storage,
        "--journal", $Journal,
        "--synchronous", $Synchronous,
        "--engine", $engine
    )
    if ($engine -eq "sqlite") { $arguments += "--sqlite" }
    else { $arguments += "--no-sqlite" }
    if ($InstrumentVfs) { $arguments += "--instrument-vfs" }
    if ($null -ne $CacheSize) {
        $arguments += @("--cache-size", $CacheSize.ToString($invariant))
    }
    return $arguments
}

function Add-HarnessOutput(
    [string[]]$output,
    [int]$runOverride
) {
    foreach ($line in $output) {
        $script:rawLines.Add($line)
        Add-Content -Path $rawLogPath -Value $line
        if ($line -notmatch "^(satsavi|sqlite),") { continue }
        if ($runOverride -gt 0) {
            $parts = $line.Split(',')
            $parts[3] = $runOverride.ToString($invariant)
            $script:dataLines.Add(($parts -join ','))
        }
        else {
            $script:dataLines.Add($line)
        }
    }
}

function Invoke-Harness(
    [string]$scenarioName,
    [string]$engine,
    [int]$processRuns,
    [int]$runOverride
) {
    $sampleLabel = if ($runOverride -gt 0) { "sample $runOverride/$Runs" } else { "$processRuns samples" }
    Write-Host "Running $scenarioName [$engine, $sampleLabel]..."
    $startedAt = Get-Date
    $arguments = New-HarnessArgs $scenarioName $processRuns $engine
    $output = @(& dotnet @arguments)
    if ($LASTEXITCODE -ne 0) {
        throw "Benchmark process failed for scenario '$scenarioName', engine '$engine'."
    }
    Add-HarnessOutput $output $runOverride
    $elapsed = (Get-Date) - $startedAt
    Write-Host "Completed $scenarioName [$engine] in $([math]::Round($elapsed.TotalSeconds, 1))s."
}

function Get-StableRows($engineRows) {
    $ordered = @($engineRows | Sort-Object { [int]$_.run })
    if ($DiscardRuns -ge $ordered.Count) {
        throw "DiscardRuns=$DiscardRuns leaves no samples for scenario '$($ordered[0].scenario)' engine '$($ordered[0].engine)'."
    }
    return @($ordered | Select-Object -Skip $DiscardRuns)
}

function Add-ScenarioTable($builder, $title, $items, $limit) {
    [void]$builder.AppendLine("")
    [void]$builder.AppendLine("## $title")
    [void]$builder.AppendLine("")
    if ($items.Count -eq 0) {
        [void]$builder.AppendLine("No scenarios.")
        return
    }

    [void]$builder.AppendLine("| Scenario | Satsavi median ms | SQLite median ms | Ratio | Satsavi MAD | SQLite MAD | Satsavi drift | SQLite drift | Satsavi B/op | SQLite B/op | Samples |")
    [void]$builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|")
    foreach ($item in ($items | Select-Object -First $limit)) {
        [void]$builder.AppendLine("| ``$($item.scenario)`` | $(Format-Ms $item.satsavi_ms) | $(Format-Ms $item.sqlite_ms) | $(Format-Ratio $item.speed_ratio)x | $(Format-Ratio $item.satsavi_mad_pct)% | $(Format-Ratio $item.sqlite_mad_pct)% | $(Format-Ratio $item.satsavi_drift_pct)% | $(Format-Ratio $item.sqlite_drift_pct)% | $(Format-Bytes $item.satsavi_alloc_per_op) | $(Format-Bytes $item.sqlite_alloc_per_op) | $($item.samples_used) |")
    }
}

function Add-SatsaviOnlyTable($builder, $title, $items, $limit) {
    [void]$builder.AppendLine("")
    [void]$builder.AppendLine("## $title")
    [void]$builder.AppendLine("")
    if ($items.Count -eq 0) {
        [void]$builder.AppendLine("No scenarios.")
        return
    }

    [void]$builder.AppendLine("| Scenario | Median ms | p95 ms | p99 ms | MAD | Drift | B/op | Samples |")
    [void]$builder.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|")
    foreach ($item in ($items | Select-Object -First $limit)) {
        [void]$builder.AppendLine("| ``$($item.scenario)`` | $(Format-Ms $item.satsavi_ms) | $(Format-Ms $item.satsavi_p95_ms) | $(Format-Ms $item.satsavi_p99_ms) | $(Format-Ratio $item.satsavi_mad_pct)% | $(Format-Ratio $item.satsavi_drift_pct)% | $(Format-Bytes $item.satsavi_alloc_per_op) | $($item.samples_used) |")
    }
}

if ($Runs -lt 1) { throw "Runs must be at least 1." }
if ($DiscardRuns -lt 0) { throw "DiscardRuns cannot be negative." }
if ($MinimumWarmupMilliseconds -lt 0) { throw "MinimumWarmupMilliseconds cannot be negative." }
if ($MinimumSampleMilliseconds -lt 0) { throw "MinimumSampleMilliseconds cannot be negative." }
if ($InputCsv -eq "" -and $DiscardRuns -ge $Runs) {
    throw "DiscardRuns must be smaller than Runs."
}

if (-not (Test-Path $OutputDir)) {
    New-Item -ItemType Directory -Path $OutputDir | Out-Null
}

$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$rawLogPath = Join-Path $OutputDir "bench-$stamp.log"
$csvPath = Join-Path $OutputDir "bench-$stamp.csv"
$summaryCsvPath = Join-Path $OutputDir "bench-$stamp.summary.csv"
$reportPath = Join-Path $OutputDir "bench-$stamp.report.md"
$rawLines = [System.Collections.Generic.List[string]]::new()
$dataLines = [System.Collections.Generic.List[string]]::new()

if ($InputCsv -ne "") {
    $csvPath = $InputCsv
    $rawLogPath = ""
    foreach ($line in (Get-Content $csvPath)) {
        if ($line -match "^(satsavi|sqlite),") { $dataLines.Add($line) }
    }
}
else {
    if (-not $NoBuild) {
        dotnet build "benchmarks\SatsaviDB.Benchmarks\SatsaviDB.Benchmarks.csproj" `
            -c $Configuration --no-restore -v minimal
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    if ($IsolationMode -eq "none") {
        $arguments = New-HarnessArgs $Scenario $Runs "both"
        $arguments = @($arguments | Where-Object { $_ -ne "--no-sqlite" })
        $arguments += "--sqlite"
        $output = @(& dotnet @arguments)
        if ($LASTEXITCODE -ne 0) { throw "Benchmark process failed." }
        Add-HarnessOutput $output 0
    }
    else {
        $listArguments = @(
            "run", "--project", "benchmarks\SatsaviDB.Benchmarks\SatsaviDB.Benchmarks.csproj",
            "-c", $Configuration, "--no-build", "--", "--list", "--scenario", $Scenario,
            "--storage", $Storage, "--journal", $Journal, "--synchronous", $Synchronous
        )
        $listOutput = @(& dotnet @listArguments)
        if ($LASTEXITCODE -ne 0) { throw "Unable to enumerate benchmark scenarios." }
        $listed = @($listOutput | ConvertFrom-Csv)
        if ($listed.Count -eq 0) { throw "Scenario filter '$Scenario' matched no benchmarks." }
        $undersized = @($listed | Where-Object { [int]$_.minimum_rows -gt $Rows })
        foreach ($benchmark in $undersized) {
            Write-Host "Skipping $($benchmark.scenario): it needs at least $($benchmark.minimum_rows) rows."
        }
        $listed = @($listed | Where-Object { [int]$_.minimum_rows -le $Rows })
        if ($listed.Count -eq 0) { throw "Every scenario matched by '$Scenario' needs more than $Rows rows." }

        $benchmarkIndex = 0
        foreach ($benchmark in $listed) {
            $hasSqlite = [bool]::Parse($benchmark.sqlite)
            if ($IsolationMode -eq "sample") {
                for ($run = 1; $run -le $Runs; $run++) {
                    $sqliteFirst = $hasSqlite -and ((($benchmarkIndex + $run) % 2) -eq 0)
                    if ($sqliteFirst) {
                        Invoke-Harness $benchmark.scenario "sqlite" 1 $run
                        Invoke-Harness $benchmark.scenario "satsavi" 1 $run
                    }
                    else {
                        Invoke-Harness $benchmark.scenario "satsavi" 1 $run
                        if ($hasSqlite) { Invoke-Harness $benchmark.scenario "sqlite" 1 $run }
                    }
                }
            }
            else {
                $sqliteFirst = $hasSqlite -and (($benchmarkIndex % 2) -eq 1)
                if ($sqliteFirst) {
                    Invoke-Harness $benchmark.scenario "sqlite" $Runs 0
                    Invoke-Harness $benchmark.scenario "satsavi" $Runs 0
                }
                else {
                    Invoke-Harness $benchmark.scenario "satsavi" $Runs 0
                    if ($hasSqlite) { Invoke-Harness $benchmark.scenario "sqlite" $Runs 0 }
                }
            }
            $benchmarkIndex++
        }
    }

    $rawLines | Set-Content -Path $rawLogPath
    @($headers -join ',') + $dataLines | Set-Content -Path $csvPath
}

if ($dataLines.Count -eq 0) { throw "No benchmark data rows found in $csvPath." }
$rowsData = @($dataLines | ConvertFrom-Csv -Header $headers)
$baselineRows = if ($BaselineCsv -ne "") { @(Import-Csv $BaselineCsv) } else { @() }
$correctnessMismatches = [System.Collections.Generic.List[string]]::new()

$dotnetVersion = ((& dotnet --version) -join "").Trim()
$cpuDescription = if ([string]::IsNullOrWhiteSpace($env:PROCESSOR_IDENTIFIER)) {
    "unknown"
} else {
    $env:PROCESSOR_IDENTIFIER
}
$runtimeDescription = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
$runtimeArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture
$fingerprintSource = if ($InputCsv -eq "") {
    @(
        "methodology=qualified-typed-write-floor-v3",
        "configuration=$Configuration", "dotnet=$dotnetVersion", "os=$runtimeDescription",
        "architecture=$runtimeArchitecture", "cpu=$cpuDescription", "processors=$([Environment]::ProcessorCount)",
        "rows=$Rows", "iterations=$Iterations", "warmup=$Warmup",
        "minWarmupMs=$MinimumWarmupMilliseconds", "minSampleMs=$MinimumSampleMilliseconds",
        "runs=$Runs", "discardRuns=$DiscardRuns", "isolation=$IsolationMode",
        "storage=$Storage", "journal=$Journal", "synchronous=$Synchronous",
        "cacheSize=$(if ($null -eq $CacheSize) { 'default' } else { $CacheSize })",
        "instrumentVfs=$([bool]$InstrumentVfs)"
    ) -join "|"
} else {
    ""
}
$benchmarkFingerprint = if ($fingerprintSource -eq "") {
    "unavailable"
} else {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fingerprintSource))).ToLowerInvariant()
}

$summary = foreach ($group in ($rowsData | Group-Object scenario)) {
    $allSatsavi = @($group.Group | Where-Object { $_.engine -eq "satsavi" })
    $allSqlite = @($group.Group | Where-Object { $_.engine -eq "sqlite" })
    if ($allSatsavi.Count -eq 0) {
        $correctnessMismatches.Add("$($group.Name): no Satsavi measurements were produced")
        continue
    }

    $satsavi = @(Get-StableRows $allSatsavi)
    $sqlite = if ($allSqlite.Count -gt 0) { @(Get-StableRows $allSqlite) } else { @() }
    $comparisonKind = if ($sqlite.Count -gt 0) { "comparison" } else { "satsavi-only" }
    $satsaviMsValues = [double[]]@($satsavi | ForEach-Object { Convert-ToNumber $_.avg_ms })
    $sqliteMsValues = [double[]]@($sqlite | ForEach-Object { Convert-ToNumber $_.avg_ms })
    $satsaviMs = Get-Median $satsaviMsValues
    $sqliteMs = Get-Median $sqliteMsValues
    $satsaviRowsPerOpValues = [double[]]@($satsavi | ForEach-Object {
        (Convert-ToNumber $_.rows) / [math]::Max(1, (Convert-ToNumber $_.iterations))
    })
    $sqliteRowsPerOpValues = [double[]]@($sqlite | ForEach-Object {
        (Convert-ToNumber $_.rows) / [math]::Max(1, (Convert-ToNumber $_.iterations))
    })
    $satsaviRowsPerOp = Get-Median $satsaviRowsPerOpValues
    $sqliteRowsPerOp = Get-Median $sqliteRowsPerOpValues

    foreach ($value in $satsaviRowsPerOpValues) {
        if ([math]::Abs($value - $satsaviRowsPerOp) -gt 0.000001) {
            $correctnessMismatches.Add("$($group.Name): Satsavi rows/op changed between retained samples ($value vs median $satsaviRowsPerOp)")
            break
        }
    }
    foreach ($value in $sqliteRowsPerOpValues) {
        if ([math]::Abs($value - $sqliteRowsPerOp) -gt 0.000001) {
            $correctnessMismatches.Add("$($group.Name): SQLite rows/op changed between retained samples ($value vs median $sqliteRowsPerOp)")
            break
        }
    }
    if ($comparisonKind -eq "comparison") {
        if ($satsavi.Count -ne $sqlite.Count) {
            $correctnessMismatches.Add("$($group.Name): retained sample counts differ (Satsavi $($satsavi.Count), SQLite $($sqlite.Count))")
        }
        if ([math]::Abs($satsaviRowsPerOp - $sqliteRowsPerOp) -gt 0.000001) {
            $correctnessMismatches.Add("$($group.Name): Satsavi rows/op=$satsaviRowsPerOp, SQLite rows/op=$sqliteRowsPerOp")
        }
    }

    $satsaviValidation = @($satsavi | Where-Object {
        $null -ne $_.validation_rows -and $_.validation_rows -ne "" -and (Convert-ToNumber $_.validation_rows) -ge 0
    } | ForEach-Object { "$(Convert-ToInt64 $_.validation_rows)|$(Convert-ToInt64 $_.validation_checksum)" } | Select-Object -Unique)
    $sqliteValidation = @($sqlite | Where-Object {
        $null -ne $_.validation_rows -and $_.validation_rows -ne "" -and (Convert-ToNumber $_.validation_rows) -ge 0
    } | ForEach-Object { "$(Convert-ToInt64 $_.validation_rows)|$(Convert-ToInt64 $_.validation_checksum)" } | Select-Object -Unique)
    if ($satsaviValidation.Count -gt 1) {
        $correctnessMismatches.Add("$($group.Name): Satsavi validation result changed between retained samples")
    }
    if ($sqliteValidation.Count -gt 1) {
        $correctnessMismatches.Add("$($group.Name): SQLite validation result changed between retained samples")
    }
    if ($comparisonKind -eq "comparison" -and (($satsaviValidation.Count -eq 0) -xor ($sqliteValidation.Count -eq 0))) {
        $correctnessMismatches.Add("$($group.Name): validation result was recorded for only one engine")
    }
    if ($comparisonKind -eq "comparison" -and $satsaviValidation.Count -gt 0 -and $sqliteValidation.Count -gt 0 -and
        $satsaviValidation[0] -ne $sqliteValidation[0]) {
        $correctnessMismatches.Add("$($group.Name): validation result differs (Satsavi $($satsaviValidation[0]), SQLite $($sqliteValidation[0]))")
    }

    $baseline = $baselineRows | Where-Object { $_.scenario -eq $group.Name } | Select-Object -First 1
    $baselineUsable = $null -ne $baseline -and (Test-TrueValue $baseline.stable) -and
        $benchmarkFingerprint -ne "unavailable" -and
        $baseline.benchmark_fingerprint -eq $benchmarkFingerprint
    $baselineMs = if ($baselineUsable) { Convert-ToNumber $baseline.satsavi_ms } else { 0.0 }
    $regressionPercent = if ($baselineMs -gt 0) { (($satsaviMs / $baselineMs) - 1.0) * 100.0 } else { 0.0 }

    [pscustomobject]@{
        category = $satsavi[0].category
        scenario = $group.Name
        comparison_kind = $comparisonKind
        benchmark_fingerprint = $benchmarkFingerprint
        seed_rows = if ($InputCsv -eq "") { $Rows } else { 0 }
        iterations_per_sample = Get-Median ([double[]]@($satsavi | ForEach-Object { Convert-ToNumber $_.iterations }))
        isolation_mode = if ($InputCsv -eq "") { $IsolationMode } else { "imported" }
        discarded_runs = $DiscardRuns
        minimum_warmup_ms = if ($InputCsv -eq "") { $MinimumWarmupMilliseconds } else { 0 }
        minimum_sample_ms = if ($InputCsv -eq "") { $MinimumSampleMilliseconds } else { 0 }
        rows_per_op = $satsaviRowsPerOp
        samples_total = if ($comparisonKind -eq "comparison") { [math]::Min($allSatsavi.Count, $allSqlite.Count) } else { $allSatsavi.Count }
        samples_used = if ($comparisonKind -eq "comparison") { [math]::Min($satsavi.Count, $sqlite.Count) } else { $satsavi.Count }
        satsavi_iterations_per_sample = Get-Median ([double[]]@($satsavi | ForEach-Object { Convert-ToNumber $_.iterations }))
        sqlite_iterations_per_sample = Get-Median ([double[]]@($sqlite | ForEach-Object { Convert-ToNumber $_.iterations }))
        satsavi_ms = $satsaviMs
        sqlite_ms = $sqliteMs
        satsavi_p95_ms = Get-Median ([double[]]@($satsavi | ForEach-Object { Convert-ToNumber $_.p95_ms }))
        sqlite_p95_ms = Get-Median ([double[]]@($sqlite | ForEach-Object { Convert-ToNumber $_.p95_ms }))
        satsavi_p99_ms = Get-Median ([double[]]@($satsavi | ForEach-Object { Convert-ToNumber $_.p99_ms }))
        sqlite_p99_ms = Get-Median ([double[]]@($sqlite | ForEach-Object { Convert-ToNumber $_.p99_ms }))
        satsavi_mad_pct = Get-MadPercent $satsaviMsValues $satsaviMs
        sqlite_mad_pct = Get-MadPercent $sqliteMsValues $sqliteMs
        satsavi_drift_pct = Get-DriftPercent $satsaviMsValues $satsaviMs
        sqlite_drift_pct = Get-DriftPercent $sqliteMsValues $sqliteMs
        speed_ratio = if ($sqliteMs -eq 0) { 0 } else { $satsaviMs / $sqliteMs }
        satsavi_alloc_per_op = Get-Median ([double[]]@($satsavi | ForEach-Object {
            (Convert-ToNumber $_.allocated_bytes) / [math]::Max(1, (Convert-ToNumber $_.iterations))
        }))
        sqlite_alloc_per_op = Get-Median ([double[]]@($sqlite | ForEach-Object {
            (Convert-ToNumber $_.allocated_bytes) / [math]::Max(1, (Convert-ToNumber $_.iterations))
        }))
        baseline_usable = $baselineUsable
        baseline_satsavi_ms = $baselineMs
        regression_pct = $regressionPercent
    }
}

$summary = @($summary)
foreach ($item in $summary) {
    $stabilityReasons = [System.Collections.Generic.List[string]]::new()
    if ($item.samples_used -lt 5) {
        $stabilityReasons.Add("only $($item.samples_used) retained samples (minimum 5)")
    }
    if ($item.satsavi_mad_pct -gt $StabilityThresholdPercent) {
        $stabilityReasons.Add("Satsavi MAD $([math]::Round($item.satsavi_mad_pct, 2))%")
    }
    if ($item.comparison_kind -eq "comparison" -and $item.sqlite_mad_pct -gt $StabilityThresholdPercent) {
        $stabilityReasons.Add("SQLite MAD $([math]::Round($item.sqlite_mad_pct, 2))%")
    }
    if ($item.satsavi_drift_pct -gt $StabilityThresholdPercent) {
        $stabilityReasons.Add("Satsavi drift $([math]::Round($item.satsavi_drift_pct, 2))%")
    }
    if ($item.comparison_kind -eq "comparison" -and $item.sqlite_drift_pct -gt $StabilityThresholdPercent) {
        $stabilityReasons.Add("SQLite drift $([math]::Round($item.sqlite_drift_pct, 2))%")
    }
    $item | Add-Member -NotePropertyName stable -NotePropertyValue ($stabilityReasons.Count -eq 0)
    $item | Add-Member -NotePropertyName stability_notes -NotePropertyValue ($stabilityReasons -join "; ")
}

$summary | Sort-Object speed_ratio -Descending | Export-Csv -NoTypeInformation -Path $summaryCsvPath
$unstable = @($summary | Where-Object { -not $_.stable } | Sort-Object @{ Expression = {
    [math]::Max(
        [math]::Max($_.satsavi_mad_pct, $_.sqlite_mad_pct),
        [math]::Max($_.satsavi_drift_pct, $_.sqlite_drift_pct))
}; Descending = $true })
$unstableComparable = @($unstable | Where-Object { $_.comparison_kind -eq "comparison" })
$unstableSatsaviOnly = @($unstable | Where-Object { $_.comparison_kind -eq "satsavi-only" })
$stableSummary = @($summary | Where-Object { $_.stable })
$comparableStable = @($stableSummary | Where-Object { $_.comparison_kind -eq "comparison" })
$satsaviOnly = @($stableSummary | Where-Object { $_.comparison_kind -eq "satsavi-only" } | Sort-Object scenario)
$wins = @($comparableStable | Where-Object { $_.speed_ratio -lt 0.95 } | Sort-Object speed_ratio)
$losses = @($comparableStable | Where-Object { $_.speed_ratio -gt 1.05 } | Sort-Object speed_ratio -Descending)
$near = @($comparableStable | Where-Object { $_.speed_ratio -ge 0.95 -and $_.speed_ratio -le 1.05 } | Sort-Object scenario)
$regressions = @($stableSummary | Where-Object {
    $_.baseline_satsavi_ms -gt 0 -and $_.regression_pct -gt $RegressionThresholdPercent
} | Sort-Object regression_pct -Descending)
$eligibleBaselineRows = @($summary | Where-Object { $_.baseline_usable })
$matchedBaselineRows = @($summary | Where-Object {
    $scenarioName = $_.scenario
    $null -ne ($baselineRows | Where-Object { $_.scenario -eq $scenarioName } | Select-Object -First 1)
})

$gitCommit = ((& git rev-parse --short HEAD 2>$null) -join "").Trim()
$gitDirty = @(& git status --porcelain 2>$null).Count -gt 0
$report = [System.Text.StringBuilder]::new()
[void]$report.AppendLine("# SatsaviDB Benchmark Summary")
[void]$report.AppendLine("")
[void]$report.AppendLine("- Generated: $(Get-Date -Format "yyyy-MM-dd HH:mm:ss zzz")")
[void]$report.AppendLine("- Git: ``$gitCommit``$(if ($gitDirty) { ' (dirty)' } else { '' })")
[void]$report.AppendLine("- Runtime: .NET $dotnetVersion; $runtimeDescription; $runtimeArchitecture")
[void]$report.AppendLine("- CPU: $cpuDescription; logical processors: $([Environment]::ProcessorCount)")
[void]$report.AppendLine($(if ($InputCsv -eq "") {
    "- Seed rows: $Rows; minimum iterations/sample: $Iterations; eligible read/prepare/write warmup floor: $MinimumWarmupMilliseconds ms; read/prepare sample floor: $MinimumSampleMilliseconds ms; qualified write floor: 100000 operations (capped for destructive writes)"
} else {
    "- Input mode: imported CSV; seed size, warmup, isolation, and original scenario filter are not encoded in the legacy raw CSV"
}))
[void]$report.AppendLine($(if ($InputCsv -eq "") {
    "- Warmup iterations: $Warmup; samples: $Runs; discarded startup samples: $DiscardRuns"
} else {
    "- Discarded startup samples during this summary: $DiscardRuns"
}))
if ($InputCsv -eq "") {
    [void]$report.AppendLine("- Isolation: $IsolationMode; scenario filter: $Scenario")
    [void]$report.AppendLine("- Storage: $Storage; journal: $Journal; synchronous: $Synchronous; cache size: $(if ($null -eq $CacheSize) { 'default' } else { $CacheSize })")
}
[void]$report.AppendLine("- Statistic: median of retained samples; stability: median absolute deviation / median")
[void]$report.AppendLine("- Stability gate: at least five retained samples, MAD <= $StabilityThresholdPercent%, and retained first-half/second-half drift <= $StabilityThresholdPercent% for every measured engine")
[void]$report.AppendLine("- Allocation scope: managed allocations observed by each .NET provider; SQLite native allocations are not included")
[void]$report.AppendLine("- Benchmark fingerprint: ``$benchmarkFingerprint``")
if ($BaselineCsv -ne "") {
    [void]$report.AppendLine("- Baseline: ``$BaselineCsv``; regression threshold: $RegressionThresholdPercent%; only stable rows with the identical benchmark fingerprint are eligible")
    [void]$report.AppendLine("- Baseline eligibility: $($eligibleBaselineRows.Count) eligible of $($matchedBaselineRows.Count) matching scenario rows")
}
if ($rawLogPath -ne "") { [void]$report.AppendLine("- Raw log: ``$rawLogPath``") }
[void]$report.AppendLine("- Raw CSV: ``$csvPath``")
[void]$report.AppendLine("- Summary CSV: ``$summaryCsvPath``")

Add-ScenarioTable $report "CPU Losses" $losses 20
Add-ScenarioTable $report "CPU Wins" $wins 20
Add-ScenarioTable $report "Near Parity" $near 20
Add-ScenarioTable $report "Unstable / Inconclusive Comparisons" $unstableComparable 20
Add-SatsaviOnlyTable $report "Unstable / Inconclusive Satsavi-only Measurements" $unstableSatsaviOnly 100
Add-SatsaviOnlyTable $report "Satsavi-only Scenarios" $satsaviOnly 100

[void]$report.AppendLine("")
[void]$report.AppendLine("## Correctness Checks")
[void]$report.AppendLine("")
if ($correctnessMismatches.Count -eq 0) {
    [void]$report.AppendLine("All retained samples had consistent row counts, and all instrumented comparable scenarios produced matching result checksums.")
}
else {
    foreach ($mismatch in $correctnessMismatches) { [void]$report.AppendLine("- $mismatch") }
}

[void]$report.AppendLine("")
[void]$report.AppendLine("## Baseline Regressions")
[void]$report.AppendLine("")
if ($BaselineCsv -eq "") {
    [void]$report.AppendLine("No baseline supplied.")
}
elseif ($regressions.Count -eq 0) {
    if ($eligibleBaselineRows.Count -eq 0) {
        [void]$report.AppendLine("No compatible baseline rows were available, so no regression claim was made.")
    }
    else {
        [void]$report.AppendLine("No regressions exceeded $RegressionThresholdPercent% across $($eligibleBaselineRows.Count) compatible baseline rows.")
    }
}
else {
    foreach ($item in $regressions) {
        [void]$report.AppendLine("- ``$($item.scenario)``: $(Format-Ms $item.baseline_satsavi_ms) ms → $(Format-Ms $item.satsavi_ms) ms ($(Format-Ratio $item.regression_pct)% slower).")
    }
}

$report.ToString() | Set-Content -Path $reportPath

Write-Host "Wrote raw CSV: $csvPath"
Write-Host "Wrote summary CSV: $summaryCsvPath"
Write-Host "Wrote report: $reportPath"
Write-Host ""
Write-Host "Top stable CPU losses:"
$losses | Select-Object -First 10 scenario,
    @{Name="satsavi_ms";Expression={Format-Ms $_.satsavi_ms}},
    @{Name="sqlite_ms";Expression={Format-Ms $_.sqlite_ms}},
    @{Name="ratio";Expression={(Format-Ratio $_.speed_ratio) + "x"}},
    @{Name="satsavi_mad";Expression={(Format-Ratio $_.satsavi_mad_pct) + "%"}} |
    Format-Table -AutoSize

if ($ValidateRows -and $correctnessMismatches.Count -gt 0) {
    throw "Benchmark result validation failed for $($correctnessMismatches.Count) issue(s)."
}
if ($FailOnRegression -and $regressions.Count -gt 0) {
    throw "$($regressions.Count) benchmark regression(s) exceeded $RegressionThresholdPercent%."
}
if ($FailOnRegression -and $BaselineCsv -ne "" -and $eligibleBaselineRows.Count -eq 0) {
    throw "Regression validation requested, but no stable baseline rows had the identical benchmark fingerprint."
}
if ($FailOnUnstable -and $unstable.Count -gt 0) {
    throw "$($unstable.Count) benchmark measurement(s) failed the stability gate."
}
