# Run in a fresh pwsh -NoProfile -File process on Windows.
# No user-selectable paths or remote. Re-audit when the upstream harness changes.
param(
    [Parameter(Mandatory)]
    [ValidateSet("unit", "webdav", "s3")]
    [string]$Suite
)
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
Set-Location -LiteralPath $repo
if (Get-ChildItem Env: | Where-Object Name -Match '^(OPENCFDRIVE_|RCLONE_)') {
    throw "Inherited sync settings. Use a clean test process."
}

# The upstream stale-process cleanup matches other suites too, including
# the unit tests' rclone. Never run two suites together.
$lock = New-Object System.Threading.Mutex($false, "Local\OpenCfDrive.Custom.Baseline")
if (!$lock.WaitOne(0)) { throw "Another baseline suite is active." }
try {
    $id = [guid]::NewGuid().ToString("N")
    $work = Join-Path ([IO.Path]::GetTempPath()) "ocfd-$id"
    if ($Suite -ne "unit" -and $work -match '\s') { throw "The upstream RC arguments require a temp path without spaces." }
    New-Item -ItemType Directory -Path $work | Out-Null
    Write-Host "Isolated test directory: $work"
    $env:TEMP = $env:TMP = $work
    $env:OPENCFDRIVE_SETTINGS = Join-Path $work "settings.json"
    $env:RCLONE_CONFIG = Join-Path $work "empty.conf"
    [IO.File]::WriteAllText($env:RCLONE_CONFIG, "")
    $env:RCLONE_CACHE_DIR = Join-Path $work "cache"
    $env:NO_PROXY = "localhost,127.0.0.1,::1"
    $env:DOTNET_CLI_HOME = Join-Path $repo "artifacts\cli"
    $env:NUGET_PACKAGES = Join-Path $repo "artifacts\packages"
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = "false"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"

    if ($Suite -eq "unit") {
        dotnet test OpenCfDrive.slnx --settings coverage.runsettings --logger trx --results-directory "artifacts\unit\$id"
        exit $LASTEXITCODE
    }

    # Consult the same state-path calculation as the reset in E2E-Common.
    . .\scripts\tests\E2E-Common.ps1
    $tempRoot = Join-Path $work "mock"
    $drive = Join-Path $tempRoot "drive"
    $db = Get-StateDbPath $drive
    foreach ($path in @($tempRoot, $db, "$db-wal", "$db-shm", "$db-journal")) {
        if (Test-Path -LiteralPath $path) { throw "Test path already exists. Aborting before reset." }
    }
    $busy = Get-CimInstance Win32_Process -Filter "Name='OpenCfDrive.Service.exe' OR Name='OpenCfDrive.MockService.exe' OR Name='rclone.exe' OR Name='E2E-Proxy.exe' OR Name='dotnet.exe' OR Name='testhost.exe'" |
        Where-Object {
            ($_.Name -in "OpenCfDrive.Service.exe","OpenCfDrive.MockService.exe" -and "$($_.ExecutablePath)" -like "$repo\*\bin\*") -or
            ($_.Name -eq "rclone.exe" -and "$($_.CommandLine)" -like "*opencfdrive-e2e*") -or
            ($_.Name -eq "dotnet.exe" -and "$($_.CommandLine)" -like "*dotnet-coverage*opencfdrive-coverage-*") -or
            $_.Name -in "E2E-Proxy.exe","testhost.exe"
        }
    if ($busy) { throw "Possible overlap with upstream cleanup. Leave the other process alone." }
    & .\scripts\tests\E2E-Run-Mock.ps1 -Backend $Suite.ToLowerInvariant() -TempRoot $tempRoot -SyncRoot $drive
    exit $LASTEXITCODE
} finally {
    $lock.ReleaseMutex()
    $lock.Dispose()
}
