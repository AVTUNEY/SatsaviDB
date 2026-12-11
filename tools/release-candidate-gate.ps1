param(
    [string]$Configuration = "Release",
    [int]$HardeningSeeds = 5,
    [int]$HardeningIterations = 2000,
    [int]$HardeningSemanticIterations = 10000,
    [int]$SoakMinutes = 0,
    [string]$PhysicalEvidenceManifest = "",
    [switch]$SkipTiming,
    [ValidateSet("Strict", "HostedRunner")]
    [string]$TimingProfile = "Strict",
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($HardeningSeeds -lt 1) { throw "HardeningSeeds must be at least 1." }
if ($HardeningIterations -lt 1) { throw "HardeningIterations must be at least 1." }
if ($HardeningSemanticIterations -lt 1) { throw "HardeningSemanticIterations must be at least 1." }
if ($SoakMinutes -lt 0) { throw "SoakMinutes cannot be negative." }

function Invoke-Gate([string]$Name, [scriptblock]$Action) {
    Write-Host "`n=== $Name ===" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE."
    }
}

if (-not $NoBuild) {
    Invoke-Gate "Release build" {
        dotnet build "SatsaviDB.slnx" -c $Configuration --no-restore -v minimal
    }
}

Invoke-Gate "Complete test suite" {
    dotnet test "tests/SatsaviDB.Tests/SatsaviDB.Tests.csproj" -c $Configuration `
        --no-build --logger "console;verbosity=minimal"
}

Invoke-Gate "NuGet package contract" {
    & "$PSScriptRoot/package-smoke.ps1" -Configuration $Configuration -NoRestore
}

Invoke-Gate "Host NativeAOT CLI" {
    & "$PSScriptRoot/native-cli-smoke.ps1" `
        -Configuration $Configuration -NoRestore
}

Invoke-Gate "Durability fault injection" {
    & "$PSScriptRoot/durability-gate.ps1" -Configuration $Configuration -NoBuild
}

Invoke-Gate "Randomized correctness" {
    & "$PSScriptRoot/hardening-campaign.ps1" -Configuration $Configuration `
        -NoBuild -Seeds $HardeningSeeds `
        -DifferentialIterations $HardeningIterations `
        -SemanticIterations $HardeningSemanticIterations `
        -TransactionSteps $HardeningIterations
}

Invoke-Gate "Production performance" {
    if ($SkipTiming) {
        & "$PSScriptRoot/production-benchmark-gate.ps1" `
            -Configuration $Configuration -NoBuild -SkipTiming
    }
    else {
        & "$PSScriptRoot/production-benchmark-gate.ps1" `
            -Configuration $Configuration -NoBuild -TimingProfile $TimingProfile
    }
}

if ($SoakMinutes -gt 0) {
    Invoke-Gate "Storage soak" {
        & "$PSScriptRoot/storage-soak.ps1" -Configuration $Configuration `
            -NoBuild -DurationMinutes $SoakMinutes
    }
}

if (-not [string]::IsNullOrWhiteSpace($PhysicalEvidenceManifest)) {
    Invoke-Gate "Physical power-loss evidence" {
        & "$PSScriptRoot/validate-powerloss-evidence.ps1" `
            -Manifest $PhysicalEvidenceManifest -RequirePhysical
    }
}
else {
    Write-Warning "Physical power-loss evidence was not supplied; physical power-loss qualification remains pending."
}

Write-Host "`nRelease-candidate automated gates passed." -ForegroundColor Green
