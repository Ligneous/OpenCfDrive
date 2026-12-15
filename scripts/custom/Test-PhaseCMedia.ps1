#requires -Version 7.2
# Inert bytes only. Never start Sandbox, an installer or the app.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PhaseC-Media.ps1')

function Confirm-Denial([scriptblock]$Action, [string]$Reason) {
    try { & $Action } catch {
        if ($Reason -and $_.Exception.Message -cne $Reason) { throw }
        return
    }
    throw 'A forbidden media configuration was accepted.'
}

$repo = $script:PhaseCRepo
Assert-PhaseCPath $repo
$out = [IO.Directory]::CreateDirectory((Join-Path $repo 'artifacts')).FullName
Assert-PhaseCPath $out
$inputFolder = (New-Item -ItemType Directory -Path (Join-Path $out ('synthetic-' + [guid]::NewGuid().ToString('N')))).FullName
$a = Join-Path $inputFolder 'one.bin'
$b = Join-Path $inputFolder 'two.bin'
[IO.File]::WriteAllText($a, 'first fixture')
[IO.File]::WriteAllText($b, 'second fixture')
$pinA = (Get-FileHash -LiteralPath $a).Hash
$pinB = (Get-FileHash -LiteralPath $b).Hash
$folder = New-PhaseCMedia $a $pinA $b $pinB
$check = { Assert-PhaseCMedia $folder $pinA $pinB }
$template = Join-Path $folder 'offline.wsb.template'
$payload = Join-Path $folder 'payload'
$text = [IO.File]::ReadAllText($template)
$policy = ([xml]$text).Configuration
foreach ($key in 'Networking','ClipboardRedirection','PrinterRedirection','AudioInput','VideoInput','vGPU') {
    if ($policy.$key -cne 'Disable') { throw 'Unsafe default.' }
    [IO.File]::WriteAllText($template, $text.Replace("<$key>Disable", "<$key>Enable"))
    Confirm-Denial $check
}
$map = $policy.MappedFolders.MappedFolder
if ($policy.LogonCommand -or $policy.ProtectedClient -cne 'Enable' -or
    @($map).Count -ne 1 -or $map.ReadOnly -cne 'true' -or $map.HostFolder -cne $payload) {
    throw 'Unsafe mapping or command.'
}
foreach ($tamper in @(
    $text.Replace('true', 'false')
    $text.Replace('<Configuration>', '<Configuration><LogonCommand/>')
    $text.Replace('<ProtectedClient>Enable', '<ProtectedClient>Disable')
    (Get-PhaseCTemplate $repo)
)) {
    [IO.File]::WriteAllText($template, $tamper)
    Confirm-Denial $check
}
[IO.File]::WriteAllText($template, $text)
& $check
Confirm-Denial { Assert-PhaseCMedia $folder $pinB $pinA }
Confirm-Denial { Assert-PhaseCMedia $folder '' $pinB }
$pathError = 'Use a canonical local path on a fixed drive.'
Confirm-Denial { Assert-PhaseCPath "$folder\..\payload" } $pathError
Confirm-Denial { Assert-PhaseCPath "$folder\%TEMP%" } $pathError
Confirm-Denial { Assert-PhaseCPath "$folder\payload\setup.exe:alternate" } $pathError
[IO.File]::WriteAllText((Join-Path $payload 'rclone.exe'), 'changed')
Confirm-Denial $check
[IO.File]::Copy($b, (Join-Path $payload 'rclone.exe'), $true)
& $check
[IO.File]::WriteAllText((Join-Path $payload 'unexpected.txt'), 'extra')
Confirm-Denial $check
Write-Host 'Offline template and synthetic media checks passed. No guest was launched.'
