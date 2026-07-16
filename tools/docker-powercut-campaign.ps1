param(
    [ValidateSet("delete", "truncate", "wal")]
    [string]$JournalMode = "wal",
    [ValidateSet("ext4", "xfs")]
    [string]$Filesystem = "ext4",
    [int]$Iterations = 5,
    [int]$Seed = 913733,
    [string]$Image = "satsavidb-powercut:local",
    [string]$EvidenceDirectory = "",
    [switch]$PreservePassingImages,
    [switch]$NoBuild
)

$ErrorActionPreference = "Stop"
if ($Iterations -lt 1) { throw "Iterations must be at least 1." }

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
if ([string]::IsNullOrWhiteSpace($EvidenceDirectory)) {
    $EvidenceDirectory = Join-Path $root "artifacts/powercut"
}
$EvidenceDirectory = [IO.Path]::GetFullPath($EvidenceDirectory)
[IO.Directory]::CreateDirectory($EvidenceDirectory) | Out-Null
$engineCommit = (& git -C $root rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($engineCommit)) {
    throw "Unable to determine the engine commit for qualification evidence."
}

if (-not $NoBuild) {
    docker build --file "$root/tools/powercut-docker/Dockerfile" --tag $Image $root
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

docker run --rm --privileged `
    --env "SATSAVI_ENGINE_COMMIT=$engineCommit" `
    --mount "type=bind,source=$EvidenceDirectory,target=/evidence" `
    $Image $JournalMode $Iterations $Seed $Filesystem `
    $(if ($PreservePassingImages) { "1" } else { "0" })
exit $LASTEXITCODE
