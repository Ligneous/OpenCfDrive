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
    'objectread.exe' = '__OBJECTREAD__'
}
$locks = [Collections.Generic.List[IO.FileStream]]::new()

function Start-ObjectProcess([string]$Program, [string]$Mode) {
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

function Invoke-ObjectProcess([string]$Program, [string]$Mode, [string[]]$Lines, [securestring]$Password) {
    $child = Start-ObjectProcess $Program $Mode
    try {
        $output = $child.StandardOutput.ReadToEndAsync()
        foreach ($line in $Lines) { $child.StandardInput.WriteLine($line) }
        if ($null -ne $Password) {
            $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password)
            try { $child.StandardInput.WriteLine([Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)) }
            finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
        }
        $child.StandardInput.Close()
        if (!$child.WaitForExit(70000)) { throw 'Timed out. Do not retry automatically.' }
        $output.GetAwaiter().GetResult().Trim()
        if ($child.ExitCode -ne 0) { throw 'Stopped. Do not retry automatically.' }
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
        Invoke-ObjectProcess 'objectread.exe' 'sample' @() $null
        return
    }
    $fields = @((Read-Host 'Expected user ID'), (Read-Host 'Expected native primary mount ID'),
        (Read-Host 'Approved synthetic prefix without catalog'))
    $digest = Invoke-ObjectProcess 'objectread.exe' 'scope' $fields $null
    if ($digest -cnotmatch '^[0-9a-f]{64}$') { throw 'Scope refused.' }
    if ($Scope) { Write-Output $digest; return }
    if ((Read-Host 'Previously reviewed private Object-read digest') -cne $digest) { throw 'Scope mismatch.' }
    if ((Read-Host 'Only after separate authorization, enter OBJECT-READ ONCE') -cne 'OBJECT-READ ONCE') { throw 'Canceled.' }
    $fields += "OBJECT-READ $digest"
    $fields += Read-Host 'Expected account email'
    $pw = Read-Host 'Dedicated app password' -AsSecureString
    try {
        Invoke-ObjectProcess 'objectread.exe' 'capture' $fields $pw
    } finally {
        $pw.Dispose()
        Write-Output 'Collector exited. Revoke the dedicated password now.'
    }
} finally {
    foreach ($lock in $locks) { $lock.Dispose() }
}
