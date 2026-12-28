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
} finally {
    if ($pipe) { $pipe.Dispose() }
    if ($task) { Unregister-ScheduledTask -TaskName $id -Confirm:$false }
    foreach ($file in @($secret,$scriptFile)) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    }
    if (Test-Path -LiteralPath $here) { [IO.Directory]::Delete($here,$false) }
}
