# Install an isolated synthetic pair for one machine-local acceptance window.
# Never provision a provider credential or import a user profile here.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:LAB_RUNNER -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_EVENT_NAME -ne 'pull_request') { throw 'Requires disposable hosted Windows' }
$id = [guid]::NewGuid().ToString('N')
$label = "OCFD-Inspection-$id"
$base = Join-Path $env:ProgramData $label
$stage = Join-Path $env:RUNNER_TEMP $label
$owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
$reader = [Security.Principal.SecurityIdentifier]::new('S-1-5-19')
$broker = [Security.Principal.SecurityIdentifier]::new('S-1-5-20')
$jobs = @()
$rules = @()
foreach ($name in 'Reader','Host') {
    dotnet publish "$PSScriptRoot/$name" -c Release -p:DeploymentCheck=true -r win-x64 --self-contained false -o "$stage/$name"
}
function Set-InspectionAcl($path,$readers,$writer) {
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($owner,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    foreach ($subject in $readers) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($subject,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ($writer) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($writer,'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl -LiteralPath $path -AclObject $acl
}
function Start-InspectionJob($role,$sid,$argument) {
    $task = "$label-$role-$([guid]::NewGuid().ToString('N'))"
    $action = @{ Execute = "$base/$role/Inspection$role.exe" }
    if ($argument) { $action.Argument = $argument }
    $principal = New-ScheduledTaskPrincipal -UserId $sid.Value -LogonType ServiceAccount
    [void](Register-ScheduledTask -TaskName $task -Principal $principal -Action (New-ScheduledTaskAction @action))
    $script:jobs += $task
    Start-ScheduledTask -TaskName $task
    return $task
}
function Wait-InspectionJob($task,[int]$expected) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 250
        $info = Get-ScheduledTaskInfo -TaskName $task
        if ($watch.Elapsed.TotalSeconds -gt 60) { throw "Timeout for $task" }
    } while ((Get-ScheduledTask -TaskName $task).State -in 'Running','Queued' -or $info.LastTaskResult -in 267011,267009)
    if ($info.LastTaskResult -ne $expected) { throw "Unexpected $task exit $($info.LastTaskResult) expected $expected" }
}
[void](New-Item -Type Directory -Path $base)
try {
    Set-InspectionAcl $base @($reader,$broker) $null
    foreach ($role in 'Reader','Host') {
        Copy-Item -LiteralPath "$stage/$role" -Destination $base -Recurse
        $exe = "$base/$role/Inspection$role.exe"
        if ((Get-FileHash $exe).Hash -ne (Get-FileHash "$stage/$role/Inspection$role.exe").Hash) { throw 'Package mismatch' }
    }
    foreach ($dir in 'Reports','Sample','Private','Issuer') { [void](New-Item -Type Directory "$base/$dir") }
    Set-InspectionAcl "$base/Reports" @() $reader
    Set-InspectionAcl "$base/Private" @() $broker
    Set-InspectionAcl "$base/Issuer" @($broker) $null
    Set-InspectionAcl "$base/Host" @($broker) $null
    Set-InspectionAcl "$base/Reader" @($reader) $null
    [IO.File]::WriteAllText("$base/Sample/example.txt",'abc')
    $policy = @{ Binding=$id; Until=[DateTimeOffset]::UtcNow.AddMinutes(10).ToUnixTimeSeconds()
        ReaderSid=$reader.Value; BrokerSid=$broker.Value; Portable=$false
        Root="$base\Sample"; Cloud='Synthetic'; Image=$null; VolumeId=$null }
    [IO.File]::WriteAllText("$base/scope.json",($policy | ConvertTo-Json))
    Wait-InspectionJob (Start-InspectionJob Reader $reader '--control') 0
    foreach ($role in 'Reader','Host') {
        $rule = "$label-$role"
        [void](New-NetFirewallRule -Name $rule -DisplayName $rule -Direction Outbound -Action Block -Profile Any -Program "$base\$role\Inspection$role.exe")
        $rules += $rule
    }
    $server = Start-InspectionJob Host $broker
    $client = Start-InspectionJob Reader $reader '--exercise'
    # The installer principal exclusively owns the issuance record. Never recreate
    # a missing ticket after a timeout or grant the same ID a second nonce.
    $ticket = "$base/Private/$id.used"
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path -LiteralPath $ticket) -or (Get-Item $ticket).Length -ne 32) {
        if ($clock.Elapsed.TotalSeconds -gt 20) { throw 'No broker reservation' }
        Start-Sleep -Milliseconds 100
    }
    if ((Get-Item $ticket).Attributes -band 1024) { throw 'Unsafe ticket' }
    $inputFile = [IO.File]::Open($ticket,'Open','Read','ReadWrite')
    try {
        $challenge = [byte[]]::new(32)
        $inputFile.ReadExactly($challenge,0,32)
        if ($inputFile.ReadByte() -ne -1) { throw 'Invalid ticket' }
    } finally { $inputFile.Dispose() }
    $issue = [IO.File]::Open("$base/Issuer/$id.issuing",'CreateNew','Write','None')
    try {
        $issue.Write($challenge,0,32)
        $issue.Flush($true)
    } finally { $issue.Dispose() }
    [IO.File]::Move("$base/Issuer/$id.issuing","$base/Issuer/$id.permit")
    Wait-InspectionJob $server 0
    Wait-InspectionJob $client 0
    if (!(Test-Path "$base/Private/$id.used") -or !(Test-Path "$base/Private/canary")) { throw 'Missing state' }
    $server = Start-InspectionJob Host $broker
    $client = Start-InspectionJob Reader $reader '--exercise'
    Wait-InspectionJob $server 1
    Wait-InspectionJob $client 1
    # Roll back only the synthetic broker marker, retaining the original for comparison.
    Move-Item -LiteralPath $ticket -Destination "$base/Issuer/original.used"
    $server = Start-InspectionJob Host $broker
    $client = Start-InspectionJob Reader $reader '--exercise'
    Wait-InspectionJob $server 7
    Wait-InspectionJob $client 1
    if ((Get-FileHash $ticket).Hash -eq (Get-FileHash "$base/Issuer/original.used").Hash) { throw 'Reused challenge' }
    [void](New-Item -Type File "$base/revoked")
    Wait-InspectionJob (Start-InspectionJob Host $broker) 1
    Wait-InspectionJob (Start-InspectionJob Reader $reader '--exercise') 1
    Write-Output 'Installed pair verified. Metadata receipt, child denial, egress, ACL, restart replay and revocation checked.'
}
finally {
    foreach ($task in $jobs) {
        if ((Get-ScheduledTask -TaskName $task).State -in 'Running','Queued') { Stop-ScheduledTask -TaskName $task }
        Unregister-ScheduledTask -TaskName $task -Confirm:$false
    }
    foreach ($rule in $rules) { Remove-NetFirewallRule -Name $rule }
    foreach ($path in $base,$stage) {
        $resolved = (Resolve-Path -LiteralPath $path).Path
        if ($resolved -ne $path -or (Split-Path $resolved -Leaf) -ne $label -or
            (Get-Item -LiteralPath $resolved).Attributes -band 1024) { throw 'Unsafe cleanup' }
        Remove-Item -LiteralPath $resolved -Recurse -Force
        if (Test-Path -LiteralPath $path) { throw 'Residual installation' }
    }
}
