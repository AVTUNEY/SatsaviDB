param(
    [string]$Configuration = "Release",
    [int]$Rows = 2000,
    [int]$Iterations = 200,
    [int]$ConcurrentOperations = 256,
    [switch]$SkipTiming,
    [ValidateSet("Strict", "HostedRunner")]
    [string]$TimingProfile = "Strict",
    [string]$ResultsFile = "",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($SkipTiming -and $TimingProfile -ne "Strict") {
    throw "-TimingProfile has no effect with -SkipTiming; pass only one of them."
}

$timingProfiles = @{
    Strict = @{ LatencyScale = 1.0; ThroughputScale = 1.0; AllocationScale = 1.0 }
    HostedRunner = @{ LatencyScale = 3.0; ThroughputScale = 0.33; AllocationScale = 1.10 }
}
$timingScales = $timingProfiles[$TimingProfile]
$latencyScale = $timingScales.LatencyScale
$throughputScale = $timingScales.ThroughputScale
$allocationScale = if ($SkipTiming) { 1.10 } else { $timingScales.AllocationScale }

if (-not $NoBuild) {
    dotnet build "benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$output = @(& dotnet run --project "benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" `
    -c $Configuration --no-build -- `
    --rows $Rows --iterations $Iterations --warmup 32 --runs 7 `
    --scenario "indexed_point,batched_commit,checkpoint,order_by_text_prepared_step,json_extract_prepared_step,fts_match_prepared_step,union_distinct,except,group_by,group_by_having,update_secondary_indexed,delete_secondary_indexed" `
    --storage file --journal wal --no-sqlite --instrument-vfs)
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

foreach ($writerCount in 1, 2, 4, 8, 16, 32) {
    $writerIterations = [Math]::Max(1, [Math]::Ceiling($ConcurrentOperations / $writerCount))
    $writerWarmup = [Math]::Max(4, [Math]::Ceiling(128 / $writerCount))
    $writerOutput = @(& dotnet run --project "benchmarks/SatsaviDB.Benchmarks/SatsaviDB.Benchmarks.csproj" `
        -c $Configuration --no-build -- `
        --rows $Rows --iterations $writerIterations --warmup $writerWarmup --runs 7 `
        --scenario "concurrent_autocommit" --writers $writerCount `
        --storage file --journal wal --no-sqlite --instrument-vfs)
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $output += $writerOutput
}

if (-not [string]::IsNullOrWhiteSpace($ResultsFile)) {
    $resultsPath = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($ResultsFile)) {
        $ResultsFile
    }
    else {
        Join-Path (Get-Location) $ResultsFile
    }))
    [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($resultsPath)) | Out-Null
    $output | Set-Content -LiteralPath $resultsPath -Encoding utf8
    Write-Host "Benchmark output written to $resultsPath"
}

$headers = "engine,category,scenario,run,iterations,rows,total_ms,avg_ms,p95_ms,p99_ms,rows_per_sec,allocated_bytes,gen0,gen1,gen2,vfs_read_calls,vfs_write_calls,vfs_sync_calls,vfs_full_sync_calls,vfs_bytes_read,vfs_bytes_written,vfs_max_file_size,validation_rows,validation_checksum".Split(',')
$rowsData = @($output | Where-Object { $_ -match '^satsavi,' } | ConvertFrom-Csv -Header $headers)
if ($rowsData.Count -eq 0) { throw "Benchmark produced no SatsaviDB rows." }

$limits = @{
    indexed_point = 2.0
    batched_commit = 20.0
    checkpoint = 40.0
    concurrent_autocommit_w1 = 10.0
    concurrent_autocommit_w2 = 15.0
    concurrent_autocommit_w4 = 30.0
    concurrent_autocommit_w8 = 75.0
    concurrent_autocommit_w16 = 150.0
    concurrent_autocommit_w32 = 300.0
    order_by_text_prepared_step = 10.0
    json_extract_prepared_step = 6.0
    fts_match_prepared_step = 5.0
    union_distinct = 2.0
    except = 2.0
    group_by = 2.0
    group_by_having = 2.0
    update_secondary_indexed = 8.0
    delete_secondary_indexed = 8.0
}
$throughputLimits = @{
    concurrent_autocommit_w1 = 300.0
    concurrent_autocommit_w2 = 500.0
    concurrent_autocommit_w4 = 700.0
    concurrent_autocommit_w8 = 600.0
    concurrent_autocommit_w16 = 400.0
    concurrent_autocommit_w32 = 250.0
}
$allocationLimits = @{
    concurrent_autocommit_w1 = 650.0
    concurrent_autocommit_w2 = 1300.0
    concurrent_autocommit_w4 = 1300.0
    concurrent_autocommit_w8 = 1350.0
    concurrent_autocommit_w16 = 1750.0
    concurrent_autocommit_w32 = 2300.0
}
$readCallLimits = @{
    concurrent_autocommit_w1 = 2.5
    concurrent_autocommit_w2 = 3.25
    concurrent_autocommit_w4 = 3.25
    concurrent_autocommit_w8 = 3.25
    # Writer scheduling changes how often readers refresh shared WAL/page state.
    # Seven isolated runs stayed below 3.85, while mixed-gate outliers reached 4.93.
    concurrent_autocommit_w16 = 5.0
    concurrent_autocommit_w32 = 8.0
}
$failures = @()
$queryAllocationPerOperationLimits = @{
    order_by_text_prepared_step = 5000.0
    json_extract_prepared_step = 216667.0
    fts_match_prepared_step = 10000.0
    union_distinct = 2200.0
    except = 1667.0
    group_by = 4500.0
    group_by_having = 4600.0
    update_secondary_indexed = 4000.0
    delete_secondary_indexed = 4667.0
}
$queryAllocationsByScenario = @{}
$validationByScenario = @{}
$writeReadsPerChangedRow = @{}
$readsPerCommitByScenario = @{}
$allocationsPerCommitByScenario = @{}
$p99ByScenario = @{}
$throughputByScenario = @{}
$syncsPerCommitByScenario = @{}
foreach ($row in $rowsData) {
    if ($row.validation_rows -ne "" -and [long]::Parse($row.validation_rows, [Globalization.CultureInfo]::InvariantCulture) -ge 0) {
        $validationKey = "$($row.validation_rows)|$($row.validation_checksum)"
        if (-not $validationByScenario.ContainsKey($row.scenario)) {
            $validationByScenario[$row.scenario] = [System.Collections.Generic.HashSet[string]]::new()
        }
        [void]$validationByScenario[$row.scenario].Add($validationKey)
    }
    $p99 = [double]::Parse($row.p99_ms, [Globalization.CultureInfo]::InvariantCulture)
    if (-not $SkipTiming -and $limits.ContainsKey($row.scenario)) {
        if (-not $p99ByScenario.ContainsKey($row.scenario)) {
            $p99ByScenario[$row.scenario] = [System.Collections.Generic.List[double]]::new()
        }
        $p99ByScenario[$row.scenario].Add($p99)
    }
    $maxFile = [long]::Parse($row.vfs_max_file_size, [Globalization.CultureInfo]::InvariantCulture)
    if ($maxFile -gt 67108864) {
        $failures += "$($row.scenario) observed file size $maxFile bytes exceeds 64 MiB"
    }
    if ($queryAllocationPerOperationLimits.ContainsKey($row.scenario)) {
        $allocated = [long]::Parse($row.allocated_bytes,
            [Globalization.CultureInfo]::InvariantCulture)
        $measuredIterations = [long]::Parse($row.iterations,
            [Globalization.CultureInfo]::InvariantCulture)
        $allocatedPerOperation = $allocated / [Math]::Max(1, $measuredIterations)
        if (-not $queryAllocationsByScenario.ContainsKey($row.scenario)) {
            $queryAllocationsByScenario[$row.scenario] = [System.Collections.Generic.List[double]]::new()
        }
        $queryAllocationsByScenario[$row.scenario].Add($allocatedPerOperation)

        $actualRows = [long]::Parse($row.rows, [Globalization.CultureInfo]::InvariantCulture)
        $expectedRows = switch ($row.scenario) {
            "order_by_text_prepared_step" { [Math]::Min($Rows, 1000) * $measuredIterations }
            "json_extract_prepared_step" { [Math]::Min($Rows, 999) * $measuredIterations }
            "fts_match_prepared_step" {
                $alphaRows = 0
                for ($i = 1; $i -le $Rows; $i++) {
                    if (($i % 3) -ne 2) { $alphaRows++ }
                }
                [Math]::Min($alphaRows, 1000) * $measuredIterations
            }
            "union_distinct" { 32 * $measuredIterations }
            "except" { 16 * $measuredIterations }
            "group_by" { 32 * $measuredIterations }
            "group_by_having" { 32 * $measuredIterations }
            default { -1 }
        }
        if ($expectedRows -ge 0 -and $actualRows -ne $expectedRows) {
            $failures += "$($row.scenario) returned $actualRows rows; expected $expectedRows"
        }

        if ($row.scenario -in @("update_secondary_indexed", "delete_secondary_indexed")) {
            $minimumChanged = [Math]::Floor($Rows / 257) * $measuredIterations
            $maximumChanged = [Math]::Ceiling($Rows / 257) * $measuredIterations
            if ($actualRows -lt $minimumChanged -or $actualRows -gt $maximumChanged) {
                $failures += "$($row.scenario) changed $actualRows rows; expected $minimumChanged..$maximumChanged"
            }
            $reads = [long]::Parse($row.vfs_read_calls,
                [Globalization.CultureInfo]::InvariantCulture)
            $readsPerChanged = if ($actualRows -gt 0) { $reads / $actualRows } else { 0 }
            if (-not $writeReadsPerChangedRow.ContainsKey($row.scenario)) {
                $writeReadsPerChangedRow[$row.scenario] = [System.Collections.Generic.List[double]]::new()
            }
            $writeReadsPerChangedRow[$row.scenario].Add($readsPerChanged)
        }
    }
    if ($row.scenario -match '^concurrent_autocommit_w(\d+)$') {
        $writers = [int]$Matches[1]
        $throughput = [double]::Parse($row.rows_per_sec, [Globalization.CultureInfo]::InvariantCulture)
        if (-not $SkipTiming) {
            if (-not $throughputByScenario.ContainsKey($row.scenario)) {
                $throughputByScenario[$row.scenario] = [System.Collections.Generic.List[double]]::new()
            }
            $throughputByScenario[$row.scenario].Add($throughput)
        }
        $syncs = [long]::Parse($row.vfs_sync_calls, [Globalization.CultureInfo]::InvariantCulture)
        $fullSyncs = [long]::Parse($row.vfs_full_sync_calls, [Globalization.CultureInfo]::InvariantCulture)
        $commits = [long]::Parse($row.rows, [Globalization.CultureInfo]::InvariantCulture)
        $allocated = [long]::Parse($row.allocated_bytes,
            [Globalization.CultureInfo]::InvariantCulture)
        $allocatedPerCommit = if ($commits -gt 0) { $allocated / $commits } else { 0 }
        if (-not $allocationsPerCommitByScenario.ContainsKey($row.scenario)) {
            $allocationsPerCommitByScenario[$row.scenario] = [System.Collections.Generic.List[double]]::new()
        }
        $allocationsPerCommitByScenario[$row.scenario].Add($allocatedPerCommit)
        $reads = [long]::Parse($row.vfs_read_calls,
            [Globalization.CultureInfo]::InvariantCulture)
        $readsPerCommit = if ($commits -gt 0) { $reads / $commits } else { 0 }
        if (-not $readsPerCommitByScenario.ContainsKey($row.scenario)) {
            $readsPerCommitByScenario[$row.scenario] = [System.Collections.Generic.List[double]]::new()
        }
        $readsPerCommitByScenario[$row.scenario].Add($readsPerCommit)
        if ($syncs -le 0 -or $fullSyncs -ne $syncs) {
            $failures += "$($row.scenario) did not use FULL durability for every sync: syncs=$syncs full=$fullSyncs"
        }
        if ($writers -ge 4) {
            if (-not $syncsPerCommitByScenario.ContainsKey($row.scenario)) {
                $syncsPerCommitByScenario[$row.scenario] = [System.Collections.Generic.List[double]]::new()
            }
            $syncsPerCommitByScenario[$row.scenario].Add(
                $(if ($commits -gt 0) { $syncs / $commits } else { 1 }))
        }
        $writes = [long]::Parse($row.vfs_write_calls, [Globalization.CultureInfo]::InvariantCulture)
        $writeLimit = $commits + [Math]::Max(16, [long]($commits / 10))
        if ($writes -gt $writeLimit) {
            $failures += "$($row.scenario) used $writes WAL writes for $commits commits; contiguous frame writes regressed"
        }
    }
}

function Get-Median([double[]]$Values) {
    $samples = @($Values | Sort-Object)
    $middle = [int][Math]::Floor($samples.Count / 2)
    if (($samples.Count % 2) -eq 0) {
        return ($samples[$middle - 1] + $samples[$middle]) / 2
    }
    return $samples[$middle]
}

# Hosted-runner scheduling and runtime startup affect tail latency, allocations,
# and connection-local cache reuse. Seven-run medians retain regression sensitivity
# without failing the gate for one adverse interleaving. Every-run durability,
# file-size, batching, and write-amplification checks remain strict.
if (-not $SkipTiming) {
    foreach ($scenario in $p99ByScenario.Keys) {
        $median = Get-Median $p99ByScenario[$scenario]
        $latencyLimit = $limits[$scenario] * $latencyScale
        if ($median -gt $latencyLimit) {
            $failures += "$scenario median p99 ${median}ms exceeds ${latencyLimit}ms ($TimingProfile)"
        }
    }
}

foreach ($scenario in $allocationsPerCommitByScenario.Keys) {
    $median = Get-Median $allocationsPerCommitByScenario[$scenario]
    # Total process allocations include runtime and thread-pool bookkeeping.
    # Shared hosted runners receive limited cross-runtime headroom; controlled
    # strict runs continue to enforce the original allocation budgets exactly.
    $allocationLimit = $allocationLimits[$scenario] * $allocationScale
    if ($median -gt $allocationLimit) {
        $failures += "$scenario median allocated $([Math]::Round($median)) bytes/commit; limit is $allocationLimit"
    }
}

foreach ($scenario in $readsPerCommitByScenario.Keys) {
    $median = Get-Median $readsPerCommitByScenario[$scenario]
    $readCallLimit = $readCallLimits[$scenario]
    if ($median -gt $readCallLimit) {
        $failures += "$scenario median was $([Math]::Round($median, 2)) reads/commit; limit is $readCallLimit"
    }
}

foreach ($scenario in $syncsPerCommitByScenario.Keys) {
    $median = Get-Median $syncsPerCommitByScenario[$scenario]
    if ($median -ge 1) {
        $failures += "$scenario median used $([Math]::Round($median, 3)) syncs/commit; group commit did not batch"
    }
}

foreach ($scenario in $queryAllocationsByScenario.Keys) {
    $median = Get-Median $queryAllocationsByScenario[$scenario]
    $limit = $queryAllocationPerOperationLimits[$scenario]
    if ($median -gt $limit) {
        $failures += "$scenario median allocated $([Math]::Round($median)) bytes/operation; limit is $limit"
    }
}

foreach ($scenario in $throughputByScenario.Keys) {
    $median = Get-Median $throughputByScenario[$scenario]
    $minimum = $throughputLimits[$scenario] * $throughputScale
    if ($median -lt $minimum) {
        $failures += "$scenario median throughput $([Math]::Round($median)) commits/s is below $minimum commits/s ($TimingProfile)"
    }
}

foreach ($scenario in $validationByScenario.Keys) {
    if ($validationByScenario[$scenario].Count -ne 1) {
        $failures += "$scenario produced inconsistent validation results across runs"
    }
}

foreach ($scenario in $writeReadsPerChangedRow.Keys) {
    $median = Get-Median $writeReadsPerChangedRow[$scenario]
    if ($median -gt 3.5) {
        $failures += "$scenario median used $([Math]::Round($median, 2)) reads/changed row; limit is 3.5"
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "ERROR: $_" -ForegroundColor Red }
    exit 1
}

$timingMode = if ($SkipTiming) { "timing skipped" } else { "timing profile $TimingProfile" }
Write-Host "Production benchmark gate passed for $($rowsData.Count) measurements ($timingMode)."
