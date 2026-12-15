# PowerShell 7. A normal build is locked. Do not enable transcripts.
[CmdletBinding()]
param(
    [ValidateSet('read','delete','replace','deny-delete','deny-replace','nonempty','empty')]
    [string]$Case = 'read',
    [switch]$Execute
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$exe = Join-Path $PSScriptRoot '../../artifacts/koofr-accept.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Missing reviewed lab executable.' }
$fields = @($Case, (Read-Host 'Expected test user ID'), (Read-Host 'Expected primary mount ID'),
    (Read-Host 'Expected mount type'), (Read-Host 'Approved synthetic prefix'))
if (!$Execute) {
    $fields | & $exe scope
    if ($LASTEXITCODE -ne 0) { throw 'Invalid isolated scope.' }
    return
}
$fields | & $exe check
if ($LASTEXITCODE -ne 0) { throw 'Locked or different approval. No connection attempted.' }
if ((Read-Host "Confirm exactly one $Case attempt by typing the case name") -cne $Case) { return }
$login = Read-Host 'Dedicated test account'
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
    if ($process.ExitCode -ne 0) { throw 'Stop. Inspect independently. Never retry an uncertain mutation.' }
} finally { $process.Dispose() }
