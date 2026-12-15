#requires -Version 7.4
# Run privately without transcripts. Offline scope review is the default.
[CmdletBinding()]
param([ValidateSet('read')][string]$Case = 'read', [switch]$Execute)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$exe = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../artifacts/koofr-readonly.exe'))
$expected = '76919882B0F73841F9CBE7CCE8CDE7E184DA8FFAE19015C6D99741AEF66C5AC2'
$lock = [IO.File]::Open($exe,'Open','Read','Read')
try {
    if ((Get-FileHash -InputStream $lock -Algorithm SHA256).Hash -cne $expected) {
        throw 'Not the reviewed read-only executable.'
    }
    $fields = @('read', (Read-Host 'Expected user ID'), (Read-Host 'Expected primary mount ID'),
        (Read-Host 'Expected mount type'), (Read-Host 'Approved synthetic prefix'))
    $scope = $fields | & $exe scope
    if ($LASTEXITCODE -ne 0 -or $scope -cnotmatch '^[0-9a-f]{64}$') { throw 'Invalid scope.' }
    if (!$Execute) { Write-Output $scope; return }
    $reviewed = Read-Host 'Enter the previously reviewed private digest after separate read authorization'
    if ($reviewed -cne $scope) { throw 'Different scope.' }
    $fields += "READ $reviewed"
    $fields | & $exe check
    if ($LASTEXITCODE -ne 0) { throw 'Scope refused.' }
    if ((Read-Host 'Type READ to authorize this metadata check only') -cne 'READ') { return }
    $login = Read-Host 'Expected account email'
    $password = Read-Host 'Dedicated app password' -AsSecureString
    $info = [Diagnostics.ProcessStartInfo]::new($exe,'run')
    $info.UseShellExecute = $false
    $info.RedirectStandardInput = $true
    $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
    $info.Environment.Clear()
    $info.Environment['SystemRoot'] = $env:SystemRoot
    $process = [Diagnostics.Process]::Start($info)
    try {
        foreach ($value in $fields) { $process.StandardInput.WriteLine($value) }
        $process.StandardInput.WriteLine($login)
        $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($password)
        try {
            $process.StandardInput.WriteLine([Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr))
        } finally {
            [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
            $password.Dispose()
        }
        $process.StandardInput.Close()
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) { throw 'Read stopped. Inspect the fixture independently.' }
    } finally { $process.Dispose() }
} finally { $lock.Dispose() }
