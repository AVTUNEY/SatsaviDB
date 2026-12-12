param(
    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "",
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$cliProject = Join-Path $repositoryRoot `
    "src/SatsaviDB.Console/SatsaviDB.Console.csproj"

if ([string]::IsNullOrWhiteSpace($RuntimeIdentifier)) {
    $os = if ($IsWindows) {
        "win"
    }
    elseif ($IsMacOS) {
        "osx"
    }
    elseif ($IsLinux) {
        "linux"
    }
    else {
        throw "The host operating system does not have a supported NativeAOT RID."
    }

    $architecture = switch (
        [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    ) {
        ([System.Runtime.InteropServices.Architecture]::X64) { "x64"; break }
        ([System.Runtime.InteropServices.Architecture]::Arm64) { "arm64"; break }
        default { throw "Only x64 and Arm64 NativeAOT hosts are supported." }
    }
    $RuntimeIdentifier = "$os-$architecture"
}

$publishDirectory = Join-Path $repositoryRoot `
    "artifacts/native/$RuntimeIdentifier"
$executableName = if ($RuntimeIdentifier.StartsWith("win-")) {
    "satsavi.exe"
}
else {
    "satsavi"
}
$executablePath = Join-Path $publishDirectory $executableName
$databasePath = Join-Path $publishDirectory "native-smoke.satsavi"

Write-Host "`n=== Publish NativeAOT CLI ($RuntimeIdentifier) ===" -ForegroundColor Cyan
$publishArguments = @(
    "publish",
    $cliProject,
    "-c", $Configuration,
    "-r", $RuntimeIdentifier,
    "--self-contained", "true",
    "-o", $publishDirectory,
    "-v", "minimal"
)
if ($NoRestore) {
    $publishArguments += "--no-restore"
}
dotnet @publishArguments
if ($LASTEXITCODE -ne 0) {
    throw "NativeAOT publish failed with exit code $LASTEXITCODE."
}
if (-not (Test-Path -LiteralPath $executablePath -PathType Leaf)) {
    throw "NativeAOT publish did not produce $executablePath."
}

Write-Host "`n=== Run standalone CLI smoke ===" -ForegroundColor Cyan
try {
    if (Test-Path -LiteralPath $databasePath) {
        Remove-Item -LiteralPath $databasePath -Force
    }

    $versionOutput = & $executablePath --version
    if ($LASTEXITCODE -ne 0 -or
        $versionOutput -notmatch "1\.0\.0-preview\.1") {
        throw "The standalone CLI did not report the expected preview version."
    }

    & $executablePath --batch $databasePath `
        -e "CREATE TABLE smoke (id INTEGER PRIMARY KEY, note TEXT NOT NULL);" `
        -e "INSERT INTO smoke VALUES (42, 'native-aot');"
    if ($LASTEXITCODE -ne 0) {
        throw "The standalone CLI could not create its smoke database."
    }

    $queryOutput = (@(& $executablePath --list --no-header $databasePath `
        -e "SELECT id, note FROM smoke;") -join "`n").Trim()
    if ($LASTEXITCODE -ne 0 -or $queryOutput -ne "42|native-aot") {
        throw "The standalone CLI reopen/query result was unexpected: $queryOutput"
    }

    $csvOutput = (@(& $executablePath --no-header $databasePath `
        -cmd ".mode csv" -e "SELECT id, note FROM smoke;") -join "`n").Trim()
    if ($LASTEXITCODE -ne 0 -or $csvOutput -ne "42,native-aot") {
        throw "The standalone CLI did not apply a -cmd dot command: $csvOutput"
    }

    & $executablePath --batch $databasePath -e "SELECT * FROM missing_table;" 2>$null
    if ($LASTEXITCODE -ne 1) {
        throw "The standalone CLI exited with $LASTEXITCODE after a failing statement; expected 1."
    }
}
finally {
    if (Test-Path -LiteralPath $databasePath) {
        Remove-Item -LiteralPath $databasePath -Force
    }
}

Write-Host "`nNativeAOT CLI smoke passed for $RuntimeIdentifier." -ForegroundColor Green
