#requires -Version 7.4
# The packager substitutes pins. This template cannot launch an unpinned tool.
[CmdletBinding(DefaultParameterSetName='Offline')]
param(
    [Parameter(ParameterSetName='Scope',Mandatory)][switch]$Scope,
    [Parameter(ParameterSetName='Read',Mandatory)][switch]$AuthorizedRead
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pins = @{
    'collect.exe' = '__COLLECT__'
    'readgate.exe' = '__READGATE__'
    'rclone.exe' = 'A85E45EA173C71FBA29698C784A2AF6173A3BAAFC522E67B409C3DE6C4AD80C7'
}
$locks = [Collections.Generic.List[IO.FileStream]]::new()

function Start-CatalogProcess([string]$Program, [string]$Mode) {
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSScriptRoot $Program))
    if ($Mode) { $info.ArgumentList.Add($Mode) }
    $info.WorkingDirectory = $PSScriptRoot
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $info.RedirectStandardOutput = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.Environment.Clear()
    $info.Environment['SystemRoot'] = $env:SystemRoot
    $info.Environment['TEMP'] = $info.Environment['TMP'] = $PSScriptRoot
    [Diagnostics.Process]::Start($info)
}

function Invoke-CatalogProcess([string]$Program, [string]$Mode, [string[]]$Lines, [securestring]$Password) {
    $child = Start-CatalogProcess $Program $Mode
    try {
        $output = $child.StandardOutput.ReadToEndAsync()
        foreach ($line in $Lines) { $child.StandardInput.WriteLine($line) }
        if ($null -ne $Password) {
            $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password)
            try { $child.StandardInput.WriteLine([Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)) }
            finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
        }
        $child.StandardInput.Close()
        if (!$child.WaitForExit(60000) -or $child.ExitCode -ne 0) { throw 'Stopped. Do not retry automatically.' }
        $output.GetAwaiter().GetResult().Trim()
    } finally {
        if (!$child.HasExited) { $child.Kill($true) }
        $child.Dispose()
    }
}

try {
    foreach ($name in $pins.Keys) {
        $path = Join-Path $PSScriptRoot $name
        if ((Get-Item -LiteralPath $path).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected link.' }
        $lock = [IO.File]::Open($path,'Open','Read','Read')
        $locks.Add($lock)
        if ((Get-FileHash -InputStream $lock -Algorithm SHA256).Hash -cne $pins[$name]) { throw 'Unexpected binary.' }
    }
    if (!$Scope -and !$AuthorizedRead) {
        Write-Output 'Offline synthetic verification'
        $projection = Invoke-CatalogProcess 'collect.exe' 'sample' @() $null
        Invoke-CatalogProcess 'readgate.exe' 'verify' @($projection) $null
        return
    }
    $fields = @((Read-Host 'Expected user ID'), (Read-Host 'Expected native primary mount ID'),
        (Read-Host 'Approved synthetic prefix without catalog'))
    $digest = Invoke-CatalogProcess 'collect.exe' 'scope' $fields $null
    if ($digest -cnotmatch '^[0-9a-f]{64}$') { throw 'Scope refused.' }
    if ($Scope) { Write-Output $digest; return }
    if ((Read-Host 'Previously reviewed private B-read digest') -cne $digest) { throw 'Scope mismatch.' }
    if ((Read-Host 'Only after separate authorization, enter B-READ ONCE') -cne 'B-READ ONCE') { throw 'Canceled.' }
    $fields += "READ $digest"
    $fields += Read-Host 'Expected account email'
    $pw = Read-Host 'Dedicated app password' -AsSecureString
    try { $projection = Invoke-CatalogProcess 'collect.exe' 'capture' $fields $pw }
    finally { $pw.Dispose() }
    # The credential-bearing process has exited. Never pipe its diagnostics to the client.
    if (!$projection) { throw 'No validated catalog.' }
    Write-Output 'Collector exited. Revoke the dedicated password now.'
    Invoke-CatalogProcess 'readgate.exe' 'verify' @($projection) $null
} finally {
    foreach ($lock in $locks) { $lock.Dispose() }
}
