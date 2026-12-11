param(
    [string]$Configuration = "Release",
    [string]$PackageVersion = "1.0.0-preview.1",
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$packageDirectory = Join-Path $repositoryRoot "artifacts/package-smoke/packages"
$packagePath = Join-Path $packageDirectory "SatsaviDB.$PackageVersion.nupkg"
$consumerPackagesDirectory = Join-Path $repositoryRoot "artifacts/package-smoke/consumer-packages"
$consumerProject = Join-Path $repositoryRoot `
    "tests/SatsaviDB.PackageConsumer/SatsaviDB.PackageConsumer.csproj"
$engineProject = Join-Path $repositoryRoot "src/SatsaviDB/SatsaviDB.csproj"

foreach ($directory in @($packageDirectory, $consumerPackagesDirectory)) {
    if (Test-Path -LiteralPath $directory) {
        Remove-Item -LiteralPath $directory -Recurse -Force
    }
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}

function Invoke-DotNet([string]$Step, [scriptblock]$Action) {
    Write-Host "`n=== $Step ===" -ForegroundColor Cyan
    & $Action
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed with exit code $LASTEXITCODE."
    }
}

Invoke-DotNet "Pack SatsaviDB" {
    if ($NoRestore) {
        dotnet pack $engineProject -c $Configuration --no-restore `
            -p:PackageVersion=$PackageVersion -o $packageDirectory
    }
    else {
        dotnet pack $engineProject -c $Configuration `
            -p:PackageVersion=$PackageVersion -o $packageDirectory
    }
}

Write-Host "`n=== Inspect package contents ===" -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $packagePath -PathType Leaf)) {
    throw "Expected package was not produced: $packagePath"
}

$requiredPackageEntries = @(
    "README.md",
    "lib/net10.0/SatsaviDB.dll",
    "lib/net10.0/SatsaviDB.xml"
)
$archive = [System.IO.Compression.ZipFile]::OpenRead($packagePath)
try {
    $entryNames = @($archive.Entries | ForEach-Object { $_.FullName })
    foreach ($requiredEntry in $requiredPackageEntries) {
        if ($requiredEntry -notin $entryNames) {
            throw "Package is missing required entry '$requiredEntry'."
        }
    }
}
finally {
    $archive.Dispose()
}

Invoke-DotNet "Restore package-only consumer" {
    dotnet restore $consumerProject --force-evaluate `
        -p:SatsaviPackageSource=$packageDirectory `
        -p:RestorePackagesPath=$consumerPackagesDirectory `
        -p:SatsaviPackageVersion=$PackageVersion
}

Invoke-DotNet "Run package-only consumer" {
    dotnet run --project $consumerProject -c $Configuration --no-restore `
        -p:SatsaviPackageSource=$packageDirectory `
        -p:RestorePackagesPath=$consumerPackagesDirectory `
        -p:SatsaviPackageVersion=$PackageVersion
}

Write-Host "`nPackage contents and package-only consumer gate passed." -ForegroundColor Green
