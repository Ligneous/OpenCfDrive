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
function Start-LabWorker([string]$ticket) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $true
    $info.StandardInputEncoding = $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.Environment['TMP'] = $info.Environment['TEMP'] = $testTemp.FullName
    $info.ArgumentList.Add($(if ($ticket) { '--reconnect' } else { '--worker' }))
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
