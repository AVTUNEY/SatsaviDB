param(
    [Parameter(Mandatory = $true)]
    [string]$Manifest,
    [int]$MinimumCuts = 10000,
    [switch]$RequirePhysical
)

$ErrorActionPreference = "Stop"
if ($MinimumCuts -lt 1) { throw "MinimumCuts must be at least 1." }

$manifestPath = [IO.Path]::GetFullPath($Manifest)
$manifestRoot = [IO.Path]::GetDirectoryName($manifestPath)
$data = Get-Content -Raw $manifestPath | ConvertFrom-Json

foreach ($field in @("campaign_id", "engine_commit", "evidence_class",
        "cut_method", "controller_host", "oracle_storage")) {
    if ($null -eq $data.$field -or [string]::IsNullOrWhiteSpace("$($data.$field)")) {
        throw "Manifest field '$field' is required."
    }
}
if (@($data.configurations).Count -eq 0) {
    throw "Manifest must contain at least one configuration."
}
if ($RequirePhysical) {
    if ($data.evidence_class -ne "physical") {
        throw "Physical qualification requires evidence_class=physical."
    }
    if ($data.cut_method -match "(?i)docker|process|device.?mapper|simulat|virtual") {
        throw "Cut method '$($data.cut_method)' is simulated, not physical."
    }
}

$seen = @{}
foreach ($configuration in @($data.configurations)) {
    foreach ($field in @("id", "os", "filesystem", "storage", "journal_mode",
            "durability", "iterations", "evidence_directory")) {
        if ($null -eq $configuration.$field -or
            [string]::IsNullOrWhiteSpace("$($configuration.$field)")) {
            throw "Configuration '$($configuration.id)' is missing '$field'."
        }
    }
    if ($configuration.durability -ne "FULL") {
        throw "Configuration '$($configuration.id)' is not FULL durability."
    }
    if ([int]$configuration.iterations -lt $MinimumCuts) {
        throw "Configuration '$($configuration.id)' declares fewer than $MinimumCuts cuts."
    }

    $directory = [IO.Path]::GetFullPath((Join-Path $manifestRoot `
        $configuration.evidence_directory))
    if (-not [IO.Directory]::Exists($directory)) {
        throw "Evidence directory '$directory' does not exist."
    }
    $results = @(Get-ChildItem $directory -Filter result.txt -File -Recurse)
    if ($results.Count -lt $MinimumCuts) {
        throw "Configuration '$($configuration.id)' has only $($results.Count) result files."
    }
    foreach ($result in $results) {
        if ((Get-Content -Raw $result.FullName) -notmatch "(?m)^PASS\b") {
            throw "Non-passing result: $($result.FullName)"
        }
    }
    $verifications = @(Get-ChildItem $directory -Filter verify.log -File -Recurse)
    if ($verifications.Count -lt $MinimumCuts) {
        throw "Configuration '$($configuration.id)' has only $($verifications.Count) verification logs."
    }
    foreach ($verification in $verifications) {
        if ((Get-Content -Raw $verification.FullName) -notmatch "(?m)^VERIFIED\|") {
            throw "Failed verification log: $($verification.FullName)"
        }
    }
    $seen["$($configuration.filesystem):$($configuration.journal_mode)"] = $true
    Write-Host "PASS $($configuration.id): $($results.Count) cuts"
}

if ($RequirePhysical) {
    foreach ($required in @("ext4:wal", "xfs:wal")) {
        if (-not $seen.ContainsKey($required)) {
            throw "Physical qualification is missing required configuration '$required'."
        }
    }
}

Write-Host "Power-loss evidence accepted for campaign '$($data.campaign_id)'."
