param(
    [ValidateSet("delete", "truncate", "wal")]
    [string]$JournalMode = "wal",
    [int]$Iterations = 5,
    [int]$Seed = 913733,
    [string]$Configuration = "Release",
    [string]$WorkingDirectory = "",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($Iterations -lt 1) { throw "Iterations must be at least 1." }

if (-not $NoBuild) {
    dotnet build "tools/SatsaviDB.MultiProcessProbe/SatsaviDB.MultiProcessProbe.csproj" `
        -c $Configuration --no-restore -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ([string]::IsNullOrWhiteSpace($WorkingDirectory)) {
    $WorkingDirectory = Join-Path ([IO.Path]::GetTempPath()) `
        "SatsaviDB_PowerCut_$([Guid]::NewGuid().ToString('N'))"
}
[IO.Directory]::CreateDirectory($WorkingDirectory) | Out-Null

$probe = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot `
    "SatsaviDB.MultiProcessProbe/bin/$Configuration/net10.0/SatsaviDB.MultiProcessProbe.dll"))
$database = Join-Path $WorkingDirectory "powercut.satsavi"
$ledger = Join-Path $WorkingDirectory "acknowledged.log"
$random = [Random]::new($Seed)

for ($iteration = 0; $iteration -lt $Iterations; $iteration++) {
    $start = [Diagnostics.ProcessStartInfo]::new("dotnet")
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add($probe)
    $start.ArgumentList.Add("powercut-workload")
    $start.ArgumentList.Add($database)
    $start.ArgumentList.Add($JournalMode)
    $start.ArgumentList.Add(($Seed + $iteration).ToString())
    $writer = [Diagnostics.Process]::Start($start)
    try {
        $acknowledged = 0
        while (-not $writer.HasExited) {
            $line = $writer.StandardOutput.ReadLine()
            if ($null -eq $line) { break }
            if ($line.StartsWith("ACK|", [StringComparison]::Ordinal)) {
                $bytes = [Text.Encoding]::UTF8.GetBytes($line + [Environment]::NewLine)
                $stream = [IO.FileStream]::new($ledger, [IO.FileMode]::Append,
                    [IO.FileAccess]::Write, [IO.FileShare]::Read)
                try {
                    $stream.Write($bytes, 0, $bytes.Length)
                    $stream.Flush($true)
                }
                finally { $stream.Dispose() }
                $acknowledged++
                if ($acknowledged -ge 1) {
                    Start-Sleep -Milliseconds $random.Next(0, 12)
                    break
                }
            }
        }
        if ($writer.HasExited) {
            throw "Writer exited before cut: $($writer.StandardError.ReadToEnd())"
        }

        # Local validation only. A real Phase 3 run replaces this line with an
        # immediate hypervisor or hardware power cut while keeping the ledger
        # on the host.
        $writer.Kill($true)
        $writer.WaitForExit(5000) | Out-Null
    }
    finally { $writer.Dispose() }

    & dotnet $probe powercut-verify $database $ledger
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Local power-cut protocol smoke passed $Iterations iterations in $JournalMode mode."
Write-Host "Evidence directory: $WorkingDirectory"
Write-Warning "Local Kill() is not physical power-loss evidence; run the documented host/guest protocol on a VM or hardware target."
