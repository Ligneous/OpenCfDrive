# Builds the installers into .\artifacts (or -OutputDir), for each
# -Architecture: x64 (the default), arm64 (Windows on ARM), or both.
#   OpenCfDrive-<version>-<arch>.msi        the Windows Installer package
#   OpenCfDrive-<version>-<arch>-setup.exe  a bootstrapper that installs the MSI
#
# The app (OpenCfDrive.exe) and the service (OpenCfDrive.Service.exe) are each
# published self-contained (no .NET install needed) as a single file, then
# packaged with WiX v5, which the build restores from NuGet.
# Both install per user into %LOCALAPPDATA%\Programs\OpenCfDrive, with no
# administrator rights.
#
# Usage:
#   .\installer\Build-Installer.ps1 -Version 1.2.3 [-Repository owner/name] [-Architecture x64, arm64]
#
# -Repository is the GitHub repository whose releases the app updates itself
# from (the release workflow passes its own). Without it, the app does not
# check for updates.

param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [ValidatePattern('^$|^[\w.-]+/[\w.-]+$')]
    [string]$Repository = "",
    [string]$OutputDir = "",
    [ValidateSet("x64", "arm64")]
    [string[]]$Architecture = @("x64"),
    [switch]$Custom
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path $PSScriptRoot
$productKey = if ($Custom) { "OpenCfDriveCustom" } else { "OpenCfDrive" }
if ($Custom) {
    if ($Repository) { throw "Custom lab builds do not support automatic updates." }
    if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $repoRoot ("artifacts\custom-" + [guid]::NewGuid().ToString("N")) }
    if (Test-Path -LiteralPath $OutputDir) { throw "Use a new Custom output directory." }
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path $repoRoot "artifacts" }
$OutputDir = [System.IO.Path]::GetFullPath($OutputDir)

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments "-p:OpenCfDriveCustom=$($Custom.IsPresent)"
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed (exit $LASTEXITCODE)." }
}

if (!$Custom) { Remove-Item -LiteralPath $OutputDir -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

foreach ($arch in $Architecture) {
    $publishDir = Join-Path $OutputDir "publish-$arch"
    # Each architecture is built in a folder of its own, and its installers
    # moved out: the rebuild for the next one cleans what the last one built.
    $buildDir = Join-Path $OutputDir "build-$arch"
    foreach ($project in "OpenCfDrive.Service", "OpenCfDrive.App") {
        Write-Host "Publishing $project $Version (win-$arch, self-contained, single file)..." -ForegroundColor Cyan
        Invoke-Dotnet @(
            "publish", (Join-Path $repoRoot "$project\$project.csproj"),
            "-c", "Release", "-r", "win-$arch", "--self-contained", "true",
            "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
            # Each exe carries its own .NET; compressed, the two take about 100 MB
            # on disk instead of about 240, for a fraction of a second at start.
            "-p:EnableCompressionInSingleFile=true",
            "-p:DebugType=None", "-p:DebugSymbols=false",
            "-p:Version=$Version", "-p:UpdateRepository=$Repository", "-o", $publishDir, "-nologo"
        )
    }

    # Not incremental: WiX's up-to-date check goes by the files the last build
    # bound, so after building another version it skips compiling and then
    # finds no installer under the new name.
    Write-Host "Building the $arch MSI..." -ForegroundColor Cyan
    Invoke-Dotnet @(
        "build", (Join-Path $PSScriptRoot "msi\OpenCfDrive.Msi.wixproj"), "--no-incremental",
        "-c", "Release", "-p:Version=$Version", "-p:InstallerPlatform=$arch", "-p:PublishDir=$publishDir\", "-o", $buildDir, "-nologo"
    )
    $msi = Join-Path $buildDir "$productKey-$Version-$arch.msi"
    if (-not (Test-Path $msi)) { throw "The MSI was not built: $msi" }

    Write-Host "Building the $arch .exe installer..." -ForegroundColor Cyan
    Invoke-Dotnet @(
        "build", (Join-Path $PSScriptRoot "bundle\OpenCfDrive.Bundle.wixproj"), "--no-incremental",
        "-c", "Release", "-p:Version=$Version", "-p:InstallerPlatform=$arch", "-p:MsiPath=$msi", "-o", $buildDir, "-nologo"
    )
    $exe = Join-Path $buildDir "$productKey-$Version-$arch-setup.exe"
    if (-not (Test-Path $exe)) { throw "The .exe installer was not built: $exe" }

    # Only the installers are the result; the rest (.wixpdb, cab) goes.
    Move-Item -LiteralPath $msi, $exe -Destination $OutputDir
    Remove-Item -LiteralPath $publishDir, $buildDir -Recurse -Force
}

Write-Host "Built:" -ForegroundColor Green
Get-ChildItem -LiteralPath $OutputDir -File | ForEach-Object { Write-Host ("  {0} ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB)) }
