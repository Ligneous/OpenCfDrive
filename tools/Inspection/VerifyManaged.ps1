$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
if ($env:LAB_RUNNER -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true' -or $env:GITHUB_EVENT_NAME -ne 'pull_request') {
    throw 'Disposable Windows only'
}
$package=Join-Path $env:RUNNER_TEMP ([Guid]::NewGuid().ToString('N'))
$base=Join-Path $env:ProgramFiles 'OpenCfDrive.Inspection29'
if (Test-Path $base) { throw 'Existing installation' }
$script="$PSScriptRoot/Manage.ps1"
$hash=& "$PSScriptRoot/Package.ps1" -Destination $package -TestProbes
function Invoke-ReaderCheck($expected) {
    # LastRunTime can repeat for two fast denials in the same second.
    $task="Reader-$([guid]::NewGuid())"
    [void](Register-ScheduledTask -TaskName $task -Action $action -Principal $principal)
    try {
        Test-ReaderExit $task $expected
    } finally {
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
}
function Test-ReaderExit($task,$expected) {
    $before=(Get-ScheduledTaskInfo $task).LastRunTime
    Start-ScheduledTask $task
    $watch=[Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 300
        $info=Get-ScheduledTaskInfo $task
        if ($watch.Elapsed.TotalSeconds -gt 45) { throw 'Reader did not exit' }
    } while ((Get-ScheduledTask $task).State -in 'Queued','Running' -or $info.LastRunTime -eq $before)
    if ($info.LastTaskResult -ne $expected) { throw "Reader exit $($info.LastTaskResult) expected $expected" }
    foreach ($name in 'OCFDInspection29','OCFDInspectionIssuer29') {
        (Get-Service $name).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(20))
    }
}
try {
    & $script -Action Install -Package $package -ManifestHash $hash -Fixture -ReaderSid S-1-5-19
    $id=(Get-Content "$base\scope.json" -Raw|ConvertFrom-Json).Binding
    $action=New-ScheduledTaskAction -Execute "$base\Reader\InspectionReader.exe" -Argument '--exercise'
    $principal=New-ScheduledTaskPrincipal -UserId S-1-5-19 -LogonType ServiceAccount
    Invoke-ReaderCheck 0
    $count=@(Get-ChildItem "$base\Private\$id" -Filter '*.received').Count
    if ($count -ne 14) { throw 'Wrong receipt count' }
    $slots = Get-ChildItem "$base\Private\$id" -Filter '*.reserved' | ForEach-Object {
        (Get-Content $_.FullName -Raw | ConvertFrom-Json).slots
    }
    if (($slots | Measure-Object -Sum).Sum -ne 20) { throw 'Incorrect response reservation' }
    Write-Output 'Virtual accounts, protected secret, mutually identified IPC and metadata receipt verified.'
    Invoke-ReaderCheck 1
    Move-Item "$base\Challenges\$id.used" "$base\Issuer\first.used"
    Move-Item "$base\Private\$id" "$base\Issuer\first.audit"
    Invoke-ReaderCheck 1
    if (Test-Path "$base\Private\$id") { throw 'Restored broker dispatched requests' }
    Move-Item "$base\Challenges\$id.used" "$base\Issuer\second.used"
    Move-Item "$base\Issuer\$id.permit" "$base\Issuer\first.permit"
    Invoke-ReaderCheck 1
    if (Test-Path "$base\Private\$id") { throw 'Witness bypass' }
    $original=[IO.File]::ReadAllBytes("$base\scope.json")
    $policy=Get-Content "$base\scope.json" -Raw | ConvertFrom-Json
    $policy.Until=[DateTimeOffset]::UtcNow.AddSeconds(-1).ToUnixTimeSeconds()
    [IO.File]::WriteAllText("$base\scope.json",($policy|ConvertTo-Json))
    Invoke-ReaderCheck 1
    [IO.File]::WriteAllBytes("$base\scope.json",$original)
    $image="$base\Reader\InspectionReader.dll"
    $module=[IO.File]::ReadAllBytes($image)
    [IO.File]::WriteAllBytes($image,[byte[]]($module + [byte]0))
    Invoke-ReaderCheck 1
    [IO.File]::WriteAllBytes($image,$module)
    & $script -Action Revoke
    Invoke-ReaderCheck 1
    Write-Output 'Consumed permit, rollback, unavailable permit and revocation rejected.'
}
catch {
    Get-ChildItem "$base\Issuer","$base\Challenges" -File -ErrorAction SilentlyContinue | Select-Object Extension,CreationTimeUtc | Out-Host
    Get-Service -Name OCFDInspection* -ErrorAction SilentlyContinue | Select-Object Name,Status | Out-Host
    Get-ChildItem $base -Recurse -File -ErrorAction SilentlyContinue | Group-Object Extension | Select-Object Name,Count | Out-Host
    foreach ($dir in 'Reports','Private','Issuer') {
        if (Test-Path "$base\$dir\failure.txt") { Get-Content "$base\$dir\failure.txt" | Out-Host }
    }
    throw
}
finally {
    if (Test-Path "$base\installed.json") { & $script -Action Remove }
    if ((Test-Path $base) -or (Get-Service OCFDInspection* -ErrorAction SilentlyContinue)) { throw 'Installation cleanup incomplete' }
}
