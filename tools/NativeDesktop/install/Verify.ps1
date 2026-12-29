# Only a disposable runner may execute the installer, crash and removal tests.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:LAB_RUNNER -ne 'github-hosted' -or !$IsWindows) { throw 'Hosted Windows only' }
$out = Join-Path $env:RUNNER_TEMP ([guid]::NewGuid().ToString('N'))
$install = Join-Path $env:ProgramFiles 'OpenCfDriveNativeTest20'
$exe = Join-Path $install 'OpenCfDriveCfLab.exe'
if (Test-Path -LiteralPath $install) { throw 'Unexpected existing installation' }
function Invoke-LabInstaller([string]$action, [string]$version) {
    $package = "$out\$version\NativeLab.msi"
    $result = Start-Process msiexec.exe -ArgumentList "$action ""$package"" /qn /norestart" -WindowStyle Hidden -PassThru -Wait
    if ($result.ExitCode -ne 0) { throw "Installer returned $($result.ExitCode)" }
}
function Start-LabWorker([string]$ticket, [switch]$Session) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.Environment['TMP'] = $info.Environment['TEMP'] = $testTemp.FullName
    $info.ArgumentList.Add($(if ($Session) { '--session' } elseif ($ticket) { '--reconnect' } else { '--worker' }))
    $process = [Diagnostics.Process]::Start($info)
    if ($ticket) { $process.StandardInput.WriteLine($ticket) }
    return $process
}
function Invoke-LabMessage([string]$message) {
    $worker.StandardInput.WriteLine($message)
    $worker.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(45)).GetAwaiter().GetResult()
}
function Assert-LabMessage([string]$message, [string]$prefix) {
    $line = Invoke-LabMessage $message
    if (!$line -or !$line.StartsWith($prefix)) { throw "Failed operation $message" }
}
function Stop-LabWorker {
    $worker.StandardInput.Close()
    if (!$worker.WaitForExit(30000) -or $worker.ExitCode) { throw 'Worker cleanup failed' }
}
foreach ($version in '0.0.1','0.0.2') {
    dotnet publish OpenCfDrive.App/OpenCfDrive.App.csproj -c Release --artifacts-path "$out/build" -o "$out/app" -p:AdoptionLab=true -p:NativeDesktopLab=true -p:CfLab=true "-p:Version=$version"
    dotnet build "$PSScriptRoot/NativeLab.wixproj" -c Release "-p:Version=$version" "-p:LabSource=$out\app" -o "$out/$version"
}
# A fresh hosted volume may not yet have a cloud filter instance.
# Exercise the existing registration and hydration contract on the same
# volume first. The installed app must still prove NOT_UNDER_SYNC_ROOT.
$env:ADOPTION_RUNNER = $env:LAB_RUNNER
dotnet test OpenCfDrive.Tests/OpenCfDrive.Tests.csproj -p:AdoptionLab=true --filter 'FullyQualifiedName~NativeWithoutRcloneResumesThenFetchesFromTls' --logger trx --results-directory "$out/check"
[xml]$check = Get-Content -LiteralPath (Get-ChildItem "$out/check" -Filter *.trx).FullName -Raw
if ($check.TestRun.ResultSummary.Counters.passed -ne 1) { throw 'Missing CFAPI preflight' }
Remove-Item Env:ADOPTION_RUNNER
$testTemp = [IO.Directory]::CreateTempSubdirectory('installed-native-')
Invoke-LabInstaller /i '0.0.1'
$worker = Start-LabWorker ''
try {
    $key = Invoke-LabMessage workspace
    if (!$key -or $key -cnotmatch '^[0-9a-f]{32}$') {
        if ($key -cmatch '^startup-[-0-9]+$') { throw $key }
        throw "Workspace unavailable (length $($key.Length), exited $($worker.HasExited), exit code $($worker.ExitCode))"
    }
    $work = Join-Path $testTemp.FullName "ocfd-native20-$key"
    Assert-LabMessage start Ready
    Assert-LabMessage scan 'Matched 3'
    Assert-LabMessage approve 'Verified 3'
    Assert-LabMessage recall Restored
    Assert-LabMessage cached-recall Cached
    Assert-LabMessage free-samples 'Released 2'
    if ([IO.File]::ReadAllText("$work/LabLocal/original") -cne ('x' * 65536) -or
        [IO.File]::ReadAllText("$work/LabLocal/résumé.txt") -cne 'example') { throw 'Failed to recall both samples' }
    $ticket = Invoke-LabMessage detach
    if ($ticket.Length -lt 64) { throw 'Detach rejected' }
    Stop-LabWorker
    Invoke-LabInstaller /i '0.0.2'
    $worker = Start-LabWorker $ticket
    Assert-LabMessage reconnect Reconnected
    if ((Invoke-LabMessage workspace) -ne $key) { throw 'Unexpected workspace' }
    Assert-LabMessage recall Restored
    $peer = "$work/LabRemote/original"
    if ([IO.File]::ReadAllText($peer) -cne ('x' * 65536)) { throw 'Peer drift' }
    foreach ($size in 73729,81922) {
        $expected = 'z' * $size
        if ($size -eq 73729) { Assert-LabMessage partial Partial }
        else { Assert-LabMessage release Released }
        [IO.File]::WriteAllText($peer, $expected)
        Assert-LabMessage revision Updated
        Assert-LabMessage recall Restored
        if ([IO.File]::ReadAllText("$work/LabLocal/original") -cne $expected) { throw 'Stale generation' }
    }
    Assert-LabMessage pause Paused
    $notes = New-Item -ItemType Directory -Path "$work/LabLocal/notes"
    $only = Join-Path $notes.FullName 'unique.txt'
    $mirror = "$work/LabRemote/notes/unique.txt"
    $handle = [IO.File]::Open($only,'CreateNew','Write')
    try { $handle.WriteByte(65) } finally { $handle.Dispose() }
    $ticket = Invoke-LabMessage ticket
    if ($ticket.Length -lt 64) { throw 'Missing crash ticket' }
    $worker.Kill()
    if (!$worker.WaitForExit(15000)) { throw 'Fault injection did not exit' }
    $worker = Start-LabWorker $ticket
    Assert-LabMessage reconnect Reconnected
    Assert-LabMessage status Paused
    if (Test-Path $mirror) { throw 'Pause bypass' }
    Assert-LabMessage resume Watching
    if ([IO.File]::ReadAllText($mirror) -cne 'A') { throw 'Lost edit' }
    Assert-LabMessage pause Paused
    [IO.File]::AppendAllText($only, 'B')
    $adopted = "$work/LabLocal/original"
    [IO.File]::AppendAllText($adopted, 'C')
    Stop-LabWorker

    # The opt-in session must survive closing every worker, without passing
    # a parent-held grant, work path or account to the replacement process.
    $worker = Start-LabWorker -Session
    Assert-LabMessage session New
    $savedKey = Invoke-LabMessage workspace
    if ($savedKey -cnotmatch '^[0-9a-f]{32}$' -or $savedKey -eq $key) { throw 'Expected a fresh workspace' }
    $saved = Join-Path $testTemp.FullName "ocfd-native20-$savedKey"
    $source = "$saved/LabLocal/original"
    $edit = "$saved/LabLocal/offline.txt"
    $dest = "$saved/LabRemote/offline.txt"
    Assert-LabMessage start Ready
    Assert-LabMessage scan 'Matched 3'
    Assert-LabMessage approve 'Verified 3'
    $old = Invoke-LabMessage ticket
    if ($old.Length -lt 64) { throw 'Missing transient ticket' }
    $temporary = Invoke-LabMessage detach
    if ($temporary.Length -lt 64) { throw 'Detach before opt-in failed' }
    Stop-LabWorker
    $worker = Start-LabWorker $temporary
    Assert-LabMessage reconnect Reconnected
    if ((Invoke-LabMessage workspace) -cne $savedKey) { throw 'Changed temporary workspace' }
    Assert-LabMessage persist Saved
    Assert-LabMessage release Released
    Stop-LabWorker
    $worker = Start-LabWorker $old
    $worker.StandardInput.Close()
    if (!$worker.WaitForExit(15000) -or !$worker.ExitCode) { throw 'A stale transient ticket survived activation' }
    $worker = Start-LabWorker -Session
    Assert-LabMessage session Restore
    Assert-LabMessage reconnect Reconnected
    if ((Invoke-LabMessage workspace) -cne $savedKey -or [IO.File]::ReadAllText($source) -cne ('x' * 65536)) {
        throw 'Failed to read a released file after restart'
    }
    Assert-LabMessage pause Paused
    Stop-LabWorker
    [IO.File]::WriteAllText($edit, 'unsent')
    $worker = Start-LabWorker -Session
    Assert-LabMessage session Restore
    Assert-LabMessage reconnect Reconnected
    Assert-LabMessage status Paused
    if (Test-Path -LiteralPath $dest) { throw 'Pause was lost across exit' }
    $worker.Kill()
    if (!$worker.WaitForExit(15000)) { throw 'Saved worker did not exit' }
    $worker = Start-LabWorker -Session
    Assert-LabMessage session Restore
    Assert-LabMessage reconnect Reconnected
    Assert-LabMessage status Paused
    if (Test-Path -LiteralPath $dest) { throw 'Pause was lost across a crash' }
    Assert-LabMessage resume Watching
    if ([IO.File]::ReadAllText($dest) -cne 'unsent') { throw 'Missed offline edit' }
    Assert-LabMessage revoke Revoked
    Stop-LabWorker
    $worker = Start-LabWorker -Session
    Assert-LabMessage session New
    if ((Invoke-LabMessage workspace) -ceq $savedKey) { throw 'Revoked session reopened' }
    Stop-LabWorker
    # An editor can replace a hydrated placeholder with an ordinary file.
    # Its old admission must never authorize releasing the local replacement.
    $worker = Start-LabWorker ''
    $fresh = Invoke-LabMessage workspace
    if ($fresh -cnotmatch '^[0-9a-f]{32}$' -or $fresh -in @($key, $savedKey)) { throw 'Expected a new lab' }
    $different = Join-Path $testTemp.FullName "ocfd-native20-$fresh"
    $localEdit = "$different/LabLocal/original"
    $peerEdit = "$different/LabRemote/original"
    Assert-LabMessage start Ready
    Assert-LabMessage scan 'Matched 3'
    Assert-LabMessage approve 'Verified 3'
    Assert-LabMessage pause Paused
    [IO.File]::WriteAllText("$different/LabLocal/save.tmp", 'local replacement')
    [IO.File]::Move("$different/LabLocal/save.tmp", $localEdit, $true)
    [IO.File]::WriteAllText($peerEdit, 'peer edit')
    Assert-LabMessage resume 'Paused • Placeholder replaced'
    Assert-LabMessage release 'Paused • Placeholder replaced'
    $progress = Invoke-LabMessage progress | ConvertFrom-Json
    if (!$progress.Blocked -or !$progress.Status.StartsWith('Paused • Placeholder replaced')) { throw 'Missing review' }
    Stop-LabWorker
    if ([IO.File]::ReadAllText($localEdit) -cne 'local replacement' -or
        [IO.File]::ReadAllText($peerEdit) -cne 'peer edit') { throw 'Replacement lost' }
    if ([IO.File]::ReadAllText($edit) -cne 'unsent' -or [IO.File]::ReadAllText($source) -cne ('x' * 65536) -or
        ((Get-Item -LiteralPath $source).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Session retention failure' }
    Invoke-LabInstaller /x '0.0.2'
    if ((Test-Path $exe) -or [IO.File]::ReadAllText($only) -cne 'AB' -or
        [IO.File]::ReadAllText($mirror) -cne 'A' -or
        [IO.File]::ReadAllText($peer) -cne $expected -or
        [IO.File]::ReadAllText($adopted) -cne ($expected + 'C') -or
        ((Get-Item -LiteralPath $adopted).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Retention failure' }
    'Native test MSI installed, upgraded, recovered, removed and retained the unsent edit.'
} finally {
    if (!$worker.HasExited) { Stop-LabWorker }
}
