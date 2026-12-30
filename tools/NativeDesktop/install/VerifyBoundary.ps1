# Synthetic denial tests on disposable Windows hosts only.
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:LAB_RUNNER -ne 'github-hosted' -or
    $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_EVENT_NAME -ne 'pull_request') {
    throw 'A disposable pull request runner is required.'
}
$id = 'NativeBoundary' + [guid]::NewGuid().ToString('N')
$here = Join-Path $env:ProgramData $id
$peer = [Security.Principal.SecurityIdentifier]::new('S-1-5-19')
$self = [Security.Principal.WindowsIdentity]::GetCurrent().User
if ($self -eq $peer) { throw 'Expected distinct principals' }
$secret = Join-Path $here 'synthetic.dat'
$scriptFile = Join-Path $here 'client.ps1'
$task = $false
$pipe = $null
try {
    [void](New-Item -Type Directory -Path $here)
    $acl = Get-Acl $here
    $acl.SetAccessRuleProtection($true,$false)
    foreach ($pair in @(@($self,'FullControl'),@($peer,'ReadAndExecute'))) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $pair[0],$pair[1],'ContainerInherit,ObjectInherit','None','Allow'))
    }
    Set-Acl $here $acl
    [IO.File]::WriteAllBytes($secret,[Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $a = Get-Acl $secret
    $a.SetAccessRuleProtection($true,$false)
    $a.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($self,'FullControl','Allow'))
    Set-Acl $secret $a
    if ([IO.File]::ReadAllBytes($secret).Length -ne 32) { throw 'Fixture' }
    # Retain the actual signed proposal and its observation under the issuer ACL.
    $env:OCFD_WITNESS_RUNNER = $here
    try {
        go test -C tools/KoofrContract -mod=readonly -count=1 -tags writelab -run '^TestIsolatedWitness$' -v ./cmd/writegate
        if ($LASTEXITCODE) { throw 'Witness consumption' }
    } finally { Remove-Item Env:OCFD_WITNESS_RUNNER }
    $witness = @(Get-ChildItem -LiteralPath $here -File -Filter 'isolate-*')
    if ($witness.Count -ne 2) { throw 'Missing witness receipt' }
    foreach ($file in $witness) { Set-Acl -LiteralPath $file.FullName -AclObject $a }
    # The non-interactive peer has no write access to the script, canary or state.
    @'
$ErrorActionPreference = 'Stop'
$pipe = [IO.Pipes.NamedPipeClientStream]::new('.',(Split-Path $PSScriptRoot -Leaf),
    'InOut','None',[Security.Principal.TokenImpersonationLevel]::Identification)
try {
    $pipe.Connect(15000)
    $secret = Join-Path $PSScriptRoot synthetic.dat
    try { [void][IO.File]::ReadAllBytes($secret); throw 'Exposed' }
    catch [UnauthorizedAccessException] {}
    try { [IO.File]::WriteAllText($secret,'changed'); throw 'Mutable' }
    catch [UnauthorizedAccessException] {}
    foreach ($suffix in 'reserved','observation') {
        $marker = Join-Path $PSScriptRoot ("isolate-" + ("3" * 32) + "." + $suffix)
        try { [void][IO.File]::ReadAllBytes($marker); throw 'Exposed witness' }
        catch [UnauthorizedAccessException] {}
        try { [IO.File]::WriteAllText($marker,'changed'); throw 'Mutable witness' }
        catch [UnauthorizedAccessException] {}
    }
    # Fixed invalid, allowed and revoked requests. No caller path or URL.
    foreach ($i in 2,1,1) {
        $pipe.WriteByte($i)
        $pipe.Flush()
        if ($pipe.ReadByte() -ne [int]($i -eq 1 -and !$used)) { throw 'Authorization' }
        if ($i -eq 1) { $used = $true }
    }
    $pipe.WriteByte(42)
    $pipe.Flush()
} finally { $pipe.Dispose() }
'@ | Set-Content -LiteralPath $scriptFile -Encoding ascii
    $policy = [IO.Pipes.PipeSecurity]::new()
    $policy.AddAccessRule([IO.Pipes.PipeAccessRule]::new($peer,'ReadWrite','Allow'))
    $policy.AddAccessRule([IO.Pipes.PipeAccessRule]::new($self,'FullControl','Allow'))
    $pipe = [IO.Pipes.NamedPipeServerStreamAcl]::Create($id,'InOut',1,'Byte','Asynchronous',256,256,$policy)
    $start = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument "-NoProfile -NonInteractive -File ""$scriptFile"""
    $principal = New-ScheduledTaskPrincipal -UserId 'S-1-5-19' -LogonType ServiceAccount
    [void](Register-ScheduledTask -TaskName $id -Principal $principal -Action $start)
    $task = $true
    Start-ScheduledTask -TaskName $id
    $pipe.WaitForConnectionAsync().WaitAsync([TimeSpan]::FromSeconds(40)).GetAwaiter().GetResult()
    $actual = [Security.Principal.NTAccount]::new($pipe.GetImpersonationUserName()).Translate([Security.Principal.SecurityIdentifier])
    if ($actual -ne $peer) { throw 'IPC peer mismatch' }
    $spent = $false
    foreach ($expected in 2,1,1,42) {
        $byte = [byte[]]::new(1)
        if ($pipe.ReadAsync($byte,0,1).WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult() -ne 1 -or
            $byte[0] -ne $expected) { throw 'Unexpected or missing peer receipt' }
        if ($expected -eq 42) { break }
        $allowed = $expected -eq 1 -and !$spent
        if ($allowed) { $spent = $true }
        $pipe.WriteByte([byte]$allowed)
        $pipe.Flush()
    }
    Write-Output 'Verified distinct peer, protected canary, denied mutation and spent grant.'
    # Only the hosted job gets this build. Use the actual client executable
    # under LocalService, with a second copy under the privileged identity.
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $artifacts = Join-Path $env:RUNNER_TEMP $id
    dotnet build OpenCfDrive.App/OpenCfDrive.App.csproj --artifacts-path $artifacts -p:AdoptionLab=true -p:NativeDesktopLab=true -p:CfLab=true -p:LiveLab=true -p:LibraryLab=true -p:InspectionCheck=true
    if ($LASTEXITCODE) { throw 'Inspection build' }
    $build = Join-Path $artifacts 'bin/OpenCfDrive.App/debug'
    $client = Join-Path $here 'reader/OpenCfDriveCfLab.exe'
    $front = Join-Path $here 'host/OpenCfDriveCfLab.exe'
    $endpoint = [guid]::NewGuid().ToString('N')
    $server = $null
    $rule = $false
    function Invoke-InspectionPeer([string]$mode) {
        $action = New-ScheduledTaskAction -Execute $client -Argument "--inspection-check $mode $endpoint"
        [void](Register-ScheduledTask -TaskName "$id-$mode" -Principal $principal -Action $action)
        try {
            Start-ScheduledTask -TaskName "$id-$mode"
            $watch = [Diagnostics.Stopwatch]::StartNew()
            do {
                Start-Sleep -Milliseconds 300
                $status = Get-ScheduledTaskInfo -TaskName "$id-$mode"
                $state = (Get-ScheduledTask -TaskName "$id-$mode").State
                if ($watch.Elapsed.TotalSeconds -gt 65) { throw 'Inspection task timeout' }
            } while ($state -in 'Queued','Running' -or $status.LastTaskResult -in 267011,267009)
            if ($status.LastTaskResult -ne 0) { throw "Peer $mode failed $($status.LastTaskResult)" }
        } finally { Unregister-ScheduledTask -TaskName "$id-$mode" -Confirm:$false }
    }
    try {
        foreach ($folder in 'reader','host') {
            Copy-Item -LiteralPath $build -Destination (Join-Path $here $folder) -Recurse
        }
        [void](New-Item -Type Directory -Path "$here/fixture")
        [IO.File]::WriteAllText("$here/fixture/fixture.txt",'demo')
        Invoke-InspectionPeer control
        [void](New-NetFirewallRule -Name $id -DisplayName $id -Direction Outbound -Action Block -Program $client -Profile Any)
        $rule = $true
        $server = Start-Process -FilePath $front -ArgumentList '--inspection-check','server',$endpoint -PassThru -WindowStyle Hidden
        $watch = [Diagnostics.Stopwatch]::StartNew()
        while (!(Test-Path -LiteralPath "$here/$endpoint.ready")) {
            if ($server.HasExited -or $watch.Elapsed.TotalSeconds -gt 15) { throw 'Inspection server unavailable' }
            Start-Sleep -Milliseconds 100
        }
        Invoke-InspectionPeer reader
        if (!$server.WaitForExit(10000) -or $server.ExitCode -ne 0) { throw 'Invalid server receipt' }
        Write-Output 'Verified application path egress denial, IPC inventory, local comparison and replay refusal.'
    } finally {
        if ($rule) { Remove-NetFirewallRule -Name $id }
        if ($server -and !$server.HasExited) { [void]$server.WaitForExit(60000) }
        foreach ($leaf in 'reader','host','fixture',"$endpoint.ready") {
            $item = Join-Path $here $leaf
            if ((Test-Path -LiteralPath $item) -and (Split-Path (Resolve-Path -LiteralPath $item) -Parent) -eq $here) {
                Remove-Item -LiteralPath $item -Recurse -Force
            }
        }
    }
} finally {
    if ($pipe) { $pipe.Dispose() }
    if ($task) { Unregister-ScheduledTask -TaskName $id -Confirm:$false }
    foreach ($suffix in 'reserved','observation') {
        $marker = Join-Path $here ("isolate-" + ("3" * 32) + "." + $suffix)
        if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker }
    }
    foreach ($file in @($secret,$scriptFile)) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    }
    if (Test-Path -LiteralPath $here) { [IO.Directory]::Delete($here,$false) }
}
