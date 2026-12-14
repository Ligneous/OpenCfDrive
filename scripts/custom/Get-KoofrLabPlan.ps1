# Offline oracle only. No account, path, credential, network or filesystem input.
[CmdletBinding()]
param([ValidateRange(1, 100000)][int] $Count = 1001)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function New-SyntheticEvidence([string] $Key, [string] $Payload) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Payload)
    [pscustomobject]@{
        Key = $Key
        Bytes = $bytes.Length
        Md5 = [Convert]::ToHexString([Security.Cryptography.MD5]::HashData($bytes)).ToLowerInvariant()
        Sha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    }
}

New-SyntheticEvidence 'empty' ''
New-SyntheticEvidence 'original' 'fixture-a'
New-SyntheticEvidence 'replacement' 'fixture-b'
for ($index = 0; $index -lt $Count; $index++) {
    $key = 'entry-' + $index.ToString('D6', [Globalization.CultureInfo]::InvariantCulture)
    New-SyntheticEvidence $key $key
}
