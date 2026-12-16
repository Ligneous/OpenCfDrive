# Hosted runner extension only. The parent has just installed the test build.
# Use the disposable user's normal settings location so Windows Installer's
# deferred custom actions see exactly the same root. Never replace a file.
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:PHASE_C_RUNNER -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $Architecture -ne 'x64') { throw 'Hosted Windows x64 required.' }
if (Get-ChildItem Env: | Where-Object Name -Match '^(RCLONE_|OPENCFDRIVE_)') { throw 'Unexpected settings.' }

. (Join-Path $PSScriptRoot '../tests/E2E-Common.ps1')
$lab = (New-Item -ItemType Directory -Path (Join-Path $env:LOCALAPPDATA ('phase-c-' + [guid]::NewGuid().ToString('N')))).FullName
$script:E2ESyncRoot = (New-Item -ItemType Directory -Path (Join-Path $lab 'drive')).FullName
$script:E2EIsCloud = $true
$server = (New-Item -ItemType Directory -Path (Join-Path $lab 'store')).FullName
$config = Join-Path $lab 'synthetic.conf'
[IO.File]::WriteAllText($config, "[fixture]`ntype = alias`nremote = $server`n")
$source = Join-Path $server 'resident.txt'
[IO.File]::WriteAllText($source, 'synthetic source')
$receipt = (Get-FileHash -LiteralPath $source).Hash
$settings = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'OpenCfDrive\settings.json'
$null = [IO.Directory]::CreateDirectory((Split-Path $settings -Parent))
$rclone = (Get-Command rclone.exe -CommandType Application | Select-Object -First 1).Source
$json = @{
    SyncRoot = $script:E2ESyncRoot
    Remote = 'fixture:'
    ManageRclone = $true
    RclonePath = $rclone
    RcloneConfig = $config
    StartAtSignIn = $false
    CheckForUpdates = $false
} | ConvertTo-Json
$stream = [IO.File]::Open($settings, 'CreateNew', 'Write', 'None')
try {
    $data = [Text.Encoding]::UTF8.GetBytes($json)
    $stream.Write($data, 0, $data.Length)
} finally { $stream.Dispose() }

$app = Join-Path $folder 'OpenCfDrive.exe'
$resident = Join-Path $script:E2ESyncRoot 'resident.txt'
# Keep an editor handle across the restart. The only local copy must
# appear as a queued upload before shutdown and after restart.
$queued = Join-Path $script:E2ESyncRoot 'queued-only.txt'
$editor = $null
try {
foreach ($round in 1..2) {
    Write-Host "Starting synthetic tray cycle $round."
    $tray = Start-Process -FilePath $app -ArgumentList '--background' -PassThru -WindowStyle Hidden
    $null = $tray.Handle
    if (!(Wait-ForCondition { Test-Path -LiteralPath (Get-StateDbPath $script:E2ESyncRoot) } -TimeoutSeconds 45)) {
        throw 'No state created by the installed tray and service.'
    }
    $null = Wait-ServicePulse { param($p) $p.State -eq 'Syncing' } 'Drive did not start' 60
    $status = Get-ServiceAnswer 'status'
    if ($tray.HasExited -or !$status.Registered -or !$status.Connected -or
        !$status.Rclone.Managed -or $status.Rclone.Program -ne $rclone -or
        $status.SyncRoot -ne $script:E2ESyncRoot -or $status.Remote -cne 'fixture:') { throw 'Wrong service scope.' }
    $worker = Get-Process -Id $status.ProcessId
    if ($worker.Path -ne (Join-Path $folder 'OpenCfDrive.Service.exe')) { throw 'Unexpected worker.' }
    $null = $worker.Handle
    Get-ChildItem -LiteralPath $script:E2ESyncRoot -Force | Out-Null
    Sync-Remote
    if (!(Wait-ForCondition { Test-Path -LiteralPath $resident })) { throw 'No placeholder.' }
    $attributes = [IO.File]::GetAttributes($resident)
    if (!$attributes.HasFlag([IO.FileAttributes]::ReparsePoint) -or (Get-FileHash -LiteralPath $resident).Hash -ne $receipt) {
        throw 'Resident receipt mismatch.'
    }
    $counts = Get-ServiceAnswer 'status'
    $expected = if ($round -eq 1) { (Get-Item -LiteralPath $source).Length } else { 0 }
    if ($counts.BytesDownloaded -ne $expected) { throw 'Unexpected fetch count on first read or restart.' }
    Write-Host "Resident bytes checked for cycle $round."
    if ($round -eq 1) {
        $editor = [IO.File]::Open($queued, 'CreateNew', 'ReadWrite', 'Read')
        $queuedData = [Text.Encoding]::UTF8.GetBytes('pending editor buffer')
        $editor.Write($queuedData, 0, $queuedData.Length)
        $editor.Flush($true)
    }
    if (!(Wait-ForCondition {
        $transfers = Get-ServiceAnswer 'transfers'
        @($transfers.Recent | Where-Object {
            $_.Kind -eq 'Upload' -and $_.Path -ceq 'queued-only.txt' -and
            $_.State -eq 'Waiting' -and $_.Size -eq $queuedData.Length
        }).Count -eq 1
    })) { throw 'Missing queued local upload.' }
    if (Test-Path -LiteralPath (Join-Path $server 'queued-only.txt')) { throw 'Unexpected upload.' }
    Write-Host "Verified the waiting transfer for cycle $round. Closing tray."
    if ((Invoke-Program $app @('--quit')) -ne 0 -or !$tray.WaitForExit(30000)) { throw 'Tray did not quit.' }
    Write-Host "Stopping the verified worker for cycle $round."
    if (!(Get-ServiceAnswer 'stop').stopping -or !$worker.WaitForExit(30000)) { throw 'Service did not stop.' }
    Write-Host "Hosted tray and service cycle $round passed."
}

} finally {
    if ($null -ne $editor) { $editor.Dispose() }
}

# Create this file after both processes have stopped. Its only copy must survive.
$pending = Join-Path $script:E2ESyncRoot 'local-only.txt'
$stream = [IO.File]::Open($pending, 'CreateNew', 'Write', 'None')
try {
    $data = [Text.Encoding]::UTF8.GetBytes('never uploaded')
    $stream.Write($data, 0, $data.Length)
} finally { $stream.Dispose() }
Write-Host "Both service cycles stopped. Checking the queued and never-discovered local copies."
$localReceipt = (Get-FileHash -LiteralPath $pending).Hash
$assertRetained = {
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($queued)) -cne [Convert]::ToBase64String($queuedData) -or
        (Get-FileHash -LiteralPath $resident).Hash -ne $receipt -or
        (Get-FileHash -LiteralPath $source).Hash -ne $receipt -or
        (Get-FileHash -LiteralPath $pending).Hash -ne $localReceipt -or
        @(Get-ChildItem -LiteralPath $server -Force).Count -ne 1) { throw 'Retention mismatch.' }
}
& $assertRetained
