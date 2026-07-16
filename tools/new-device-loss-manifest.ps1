param(
    [Parameter(Mandatory = $true)]
    [string]$EvidenceDirectory,
    [string]$Output = "",
    [string]$CampaignId = "",
    [string]$EngineCommit = "",
    [string]$ControllerHost = "",
    [string]$OracleStorage = "host-bind-mounted-fsynced-ledger"
)

$ErrorActionPreference = "Stop"
$evidenceRoot = [IO.Path]::GetFullPath($EvidenceDirectory)
if (-not [IO.Directory]::Exists($evidenceRoot)) {
    throw "Evidence directory '$evidenceRoot' does not exist."
}
if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path $evidenceRoot "manifest.json"
}
$outputPath = [IO.Path]::GetFullPath($Output)
if ([string]::IsNullOrWhiteSpace($ControllerHost)) {
    $ControllerHost = [Environment]::MachineName
}

function Read-Metadata([string]$Path) {
    $values = @{}
    foreach ($line in Get-Content $Path) {
        $parts = $line -split "=", 2
        if ($parts.Count -eq 2) { $values[$parts[0]] = $parts[1] }
    }
    return $values
}

$configurations = @()
$observedCommits = [Collections.Generic.HashSet[string]]::new(
    [StringComparer]::OrdinalIgnoreCase)
foreach ($metadataFile in @(Get-ChildItem $evidenceRoot -Filter metadata.txt -File -Recurse |
        Sort-Object FullName)) {
    $metadata = Read-Metadata $metadataFile.FullName
    foreach ($field in @("kernel", "filesystem", "journal_mode", "iterations", "cut")) {
        if ([string]::IsNullOrWhiteSpace("$($metadata[$field])")) {
            throw "Metadata '$($metadataFile.FullName)' is missing '$field'."
        }
    }
    if (-not [string]::IsNullOrWhiteSpace("$($metadata.engine_commit)") -and
        $metadata.engine_commit -ne "unknown") {
        $observedCommits.Add($metadata.engine_commit) | Out-Null
    }

    $runDirectory = $metadataFile.Directory
    $relativeDirectory = [IO.Path]::GetRelativePath($evidenceRoot, $runDirectory.FullName)
    $configurations += [ordered]@{
        id = $runDirectory.Name
        os = $metadata.kernel
        filesystem = $metadata.filesystem
        storage = "loop-device-over-sparse-image"
        journal_mode = $metadata.journal_mode
        durability = "FULL"
        iterations = [int]$metadata.iterations
        evidence_directory = $relativeDirectory
    }
}
if ($configurations.Count -eq 0) {
    throw "No device-loss metadata files were found under '$evidenceRoot'."
}

if ([string]::IsNullOrWhiteSpace($EngineCommit)) {
    if ($observedCommits.Count -ne 1) {
        throw "Evidence must identify exactly one engine commit; pass -EngineCommit for legacy evidence."
    }
    $EngineCommit = @($observedCommits)[0]
} elseif ($observedCommits.Count -gt 0 -and
    ($observedCommits.Count -ne 1 -or -not $observedCommits.Contains($EngineCommit))) {
    throw "The requested engine commit does not match the evidence metadata."
}
if ([string]::IsNullOrWhiteSpace($CampaignId)) {
    $CampaignId = "device-loss-$($EngineCommit.Substring(0, [Math]::Min(8, $EngineCommit.Length)))-$([DateTime]::UtcNow.ToString('yyyyMMdd'))"
}

$cutMethods = @(
    Get-ChildItem $evidenceRoot -Filter metadata.txt -File -Recurse |
        ForEach-Object { (Read-Metadata $_.FullName).cut } |
        Sort-Object -Unique)
if ($cutMethods.Count -ne 1) {
    throw "Evidence contains multiple cut methods."
}

$manifest = [ordered]@{
    campaign_id = $CampaignId
    engine_commit = $EngineCommit
    evidence_class = "simulated-device-loss"
    cut_method = "docker-$($cutMethods[0])"
    controller_host = $ControllerHost
    oracle_storage = $OracleStorage
    configurations = $configurations
}
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputPath)) | Out-Null
$manifest | ConvertTo-Json -Depth 6 | Set-Content $outputPath
Write-Host "Device-loss manifest written to $outputPath"
