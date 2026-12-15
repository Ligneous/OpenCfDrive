# Installs a setup .exe the way a user does, checks what it put on disk and
# that the installed programs start, then removes it again and checks that
# nothing is left. CI (.github/workflows/test.yml) runs it for the x64
# installer; the arm64 one is only built.
#
#   .\scripts\tests\Test-Installer.ps1 -Setup .\artifacts\OpenCfDrive-0.0.1-x64-setup.exe -Architecture x64
#
# It installs into the user's own %LOCALAPPDATA%\Programs\OpenCfDrive: run it
# only where OpenCfDrive is not installed (a CI machine).

param(
    [Parameter(Mandatory = $true)][string]$Setup,
    [Parameter(Mandatory = $true)][ValidateSet("x64", "arm64")][string]$Architecture,
    [string]$LogFolder = (Join-Path ([System.IO.Path]::GetTempPath()) "opencfdrive-installer-test"),
    [switch]$HostedLifecycle
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($HostedLifecycle) {
    if ($env:GITHUB_ACTIONS -cne 'true' -or $env:PHASE_C_RUNNER -cne 'github-hosted' -or
        $env:RUNNER_OS -cne 'Windows' -or $Architecture -ne 'x64' -or
        (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'OpenCfDrive')) -or
        (Get-ChildItem Env: | Where-Object Name -Match '^(RCLONE_|OPENCFDRIVE_)')) {
        throw 'The lifecycle extension requires a clean hosted Windows x64 runner.'
    }
}

$Setup = (Resolve-Path -LiteralPath $Setup).ProviderPath
$folder = Join-Path $env:LOCALAPPDATA "Programs\OpenCfDrive"
$programs = @("OpenCfDrive.exe", "OpenCfDrive.Service.exe")
New-Item -ItemType Directory -Path $LogFolder -Force | Out-Null

if (Test-Path -LiteralPath $folder) { throw "OpenCfDrive is installed here already ($folder)." }

# Waits for the program itself, not for what it starts (Start-Process -Wait
# would), and gives its exit code.
function Invoke-Program([string]$FilePath, [string[]]$Arguments, [string]$Output = "") {
    $start = @{ FilePath = $FilePath; ArgumentList = $Arguments; PassThru = $true; WindowStyle = "Hidden" }
    if ($Output) { $start.RedirectStandardOutput = $Output }
    $process = Start-Process @start
    $null = $process.Handle # kept, or the exit code is lost once it ends
    $process.WaitForExit()
    return $process.ExitCode
}

# The machine a program is built for, from its PE header.
function Get-Machine([string]$Path) {
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    $header = [BitConverter]::ToInt32($bytes, 0x3C)
    switch ([BitConverter]::ToUInt16($bytes, $header + 4)) {
        0x8664 { "x64" }
        0xAA64 { "arm64" }
        default { "0x{0:X4}" -f $_ }
    }
}

Write-Host "Installing $(Split-Path -Leaf $Setup) on $env:PROCESSOR_ARCHITECTURE Windows"
$exit = Invoke-Program $Setup @("/quiet", "/norestart", "/log", "`"$(Join-Path $LogFolder 'install.log')`"")
if ($exit -ne 0) { throw "The install failed (exit $exit); see install*.log in $LogFolder." }

foreach ($program in $programs) {
    $path = Join-Path $folder $program
    if (-not (Test-Path -LiteralPath $path)) { throw "The install has no $program." }
    $machine = Get-Machine $path
    if ($machine -ne $Architecture) { throw "$program is built for $machine, not $Architecture." }
    Write-Host "  $program ($machine)"
}

# Each program starts and does what the installer asks of it: the service
# stops its other copies (none), the app closes its running copy (none).
$output = Join-Path $LogFolder "service-stop.txt"
$exit = Invoke-Program (Join-Path $folder "OpenCfDrive.Service.exe") @("--stop") $output
$said = (Get-Content -LiteralPath $output -Raw -ErrorAction SilentlyContinue)
if ($exit -ne 0 -or "$said" -notmatch "Stopped 0 running instance") { throw "OpenCfDrive.Service.exe --stop failed (exit $exit): $said" }
Write-Host "  OpenCfDrive.Service.exe --stop: $("$said".Trim())"

$exit = Invoke-Program (Join-Path $folder "OpenCfDrive.exe") @("--quit")
if ($exit -ne 0) { throw "OpenCfDrive.exe --quit failed (exit $exit)." }
Write-Host "  OpenCfDrive.exe --quit: done"

if ($HostedLifecycle) { . (Join-Path $PSScriptRoot '../custom/PhaseC-Installed.ps1') }

Write-Host "Removing it"
$exit = Invoke-Program $Setup @("/uninstall", "/quiet", "/norestart", "/log", "`"$(Join-Path $LogFolder 'uninstall.log')`"")
if ($exit -ne 0) { throw "The uninstall failed (exit $exit); see uninstall*.log in $LogFolder." }
if (Test-Path -LiteralPath $folder) {
    throw "The uninstall left $folder behind: $((Get-ChildItem -LiteralPath $folder -Force).Name -join ', ')"
}
if ($HostedLifecycle) {
    & $assertRetained
    if ([IO.File]::GetAttributes($resident).HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'The downloaded file remained a placeholder.'
    }
    Write-Host 'Uninstall retained both the downloaded file and the unsynced local file.'
}
Write-Host "Installed, ran and removed the $Architecture installer." -ForegroundColor Green
