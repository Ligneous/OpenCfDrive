# Offline only. Materialize a fresh synthetic fixture, never a caller-supplied destination.
[CmdletBinding()]
param([ValidateRange(1, 100000)][int] $Count = 1001)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$folder = [IO.Directory]::CreateTempSubdirectory('metadata-fixture-')
$entries = 0
& (Join-Path $PSScriptRoot 'Get-KoofrLabPlan.ps1') -Count $Count | ForEach-Object {
    $item = $_
    $payload = switch -CaseSensitive -Regex ($item.Key) {
        '^empty$' { '' }
        '^original$' { 'fixture-a' }
        '^replacement$' { 'fixture-b' }
        '^entry-[0-9]{6}$' { $item.Key }
        default { throw 'Unexpected fixture name.' }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($payload)
    $path = Join-Path $folder.FullName $item.Key
    $file = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
    try { $file.Write($bytes, 0, $bytes.Length) } finally { $file.Dispose() }
    if ((Get-Item -LiteralPath $path).Length -ne $item.Bytes -or
        (Get-FileHash -LiteralPath $path -Algorithm MD5).Hash -ne $item.Md5 -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $item.Sha256) {
        throw 'Fixture verification failed.'
    }
    $entries++
}
if ($entries -ne $Count + 3) { throw 'Incomplete fixture.' }
# A temporary directory name is sufficient for a local handoff.
[pscustomobject]@{ Fixture = $folder.Name; Verified = $entries }
