#Requires -Version 7.4
#Requires -RunAsAdministrator
# The hosted and reviewed paired modes share the same custody and teardown.
[CmdletBinding(DefaultParameterSetName='Fixture')]
param([Parameter(Mandatory,ParameterSetName='Fixture')][string]$Request,
      [Parameter(Mandatory,ParameterSetName='Fixture')][ValidatePattern('^[0-9a-f]{64}$')][string]$RequestHash,
      [Parameter(Mandatory,ParameterSetName='Fixture')][string]$Transfer,
      [Parameter(Mandatory,ParameterSetName='Fixture')][ValidatePattern('^[0-9a-f]{64}$')][string]$TransferHash,
      [Parameter(Mandatory,ParameterSetName='Pair')][ValidatePattern('^[0-9a-f]{64}$')][string]$BundleHash,
      [Parameter(Mandatory,ParameterSetName='Observation')][ValidatePattern('^[0-9a-f]{64}$')][string]$ObservationHash,
      [Parameter(ParameterSetName='Pair')][switch]$Reserve,
      [Parameter(ParameterSetName='Pair')][switch]$Dispatch)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$observe=$PSCmdlet.ParameterSetName -eq 'Observation'
$live=$PSCmdlet.ParameterSetName -ne 'Fixture'
if ($live){
    if($observe){$BundleHash=$ObservationHash}
    if($env:CI -or $env:GITHUB_ACTIONS -or $env:COLLISION33 -or $env:PROBE35 -or ($Reserve.IsPresent -ne $Dispatch.IsPresent)){throw 'Invalid paired deployment'}
    if([Environment]::GetFolderPath('ProgramFiles') -cne $env:ProgramFiles){throw 'Untrusted program directory'}
    $manifest="$PSScriptRoot\bundle.json"
    if((Get-FileHash -LiteralPath $manifest).Hash -ne $BundleHash){throw 'Manifest not approved'}
    $approved=Get-Content -LiteralPath $manifest -Raw|ConvertFrom-Json -AsHashtable
    $components=@('ManagedRecovery.ps1','RecoveryRoute.ps1','EnrollRecovery.ps1','order.json','template.json')
    if($observe){$components+='observe35.exe'}else{$components+=@('source35.exe','recovery35.exe')}
    if($approved.Count -ne $components.Count){throw 'Unexpected components'}
    foreach($item in $components){
        $file=Get-Item -LiteralPath "$PSScriptRoot\$item"
        if($file.LinkType -or ($file.Attributes -band 1024) -or (Get-FileHash -LiteralPath $file.FullName).Hash -ne $approved[$item]){throw 'Unapproved component'}
    }
    $serviceImage=if($observe){"$PSScriptRoot\observe35.exe"}else{"$PSScriptRoot\recovery35.exe"}
    $Request="$PSScriptRoot\template.json"
    $RequestHash=$approved['template.json'].ToLowerInvariant()
    $order=Get-Content -LiteralPath "$PSScriptRoot\order.json" -Raw|ConvertFrom-Json
    $id=$order.ID
    $template=Get-Content -LiteralPath $Request -Raw|ConvertFrom-Json
    $challenge=$template.Held.Challenge
    $keyPin=$template.ServerKey
    if($challenge -cnotmatch '^[0-9a-f]{32}$' -or $id -cnotmatch '^[0-9a-f]{32}$' -or
       $order.Request -cne $RequestHash -or $order.Until -lt [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()+900){throw 'Expired or different package'}
    $cut=$order
}else{
if ($env:LAB_RUNNER -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or $env:GITHUB_EVENT_NAME -ne 'pull_request') {throw 'Hosted PR only'}
$serviceImage=Join-Path $env:RUNNER_TEMP 'recovery33.exe'
}
$base=Join-Path $env:ProgramFiles 'OpenCfDrive.Recovery33'
$issuer='OCFDRecoveryIssuer33'
$sender='OCFDRecoverySender33'
$names=@($issuer,$sender)
if(!$live){
if ((Get-FileHash -LiteralPath $Transfer).Hash -ne $TransferHash){throw 'Transfer digest'}
$cut=Get-Content -LiteralPath $Transfer -Raw | ConvertFrom-Json -AsHashtable
$id=$cut.ID
if ($id -cnotmatch '^[0-9a-f]{32}$' -or $cut.Schema -ne 34 -or $cut.Request -cne $RequestHash -or
    $cut.Head.State -ne 'challenge-held' -or $cut.Head.Disposal.Permit.Challenge -cnotmatch '^[0-9a-f]{32}$') {throw 'Transfer scope'}
$challenge=$cut.Head.Disposal.Permit.Challenge
}
$spent="$base.spent-$challenge"
if($observe){
    if($order.Prior -cnotmatch '^[a-f0-9]{32}$' -or $order.Prior -ceq $id -or
        $order.HistoryHash -cnotmatch '^[a-f0-9]{64}$' -or $order.Claim -cnotmatch '^[a-f0-9]{64}$' -or
        !(Test-Path -LiteralPath $spent) -or [IO.File]::ReadAllText("$base.allocated-$challenge") -cne $order.Claim){
        throw 'No spent predecessor'
    }
    $old="$base.retired-$($order.Prior)"
    if((Get-Item -LiteralPath $old).Attributes -band 1024 -or
        (Get-FileHash -LiteralPath "$old\Import\handoff.json").Hash -ne $order.HistoryHash -or
        (Get-FileHash -LiteralPath "$old\Import\order.json").Hash -ne $order.Claim -or
        (Get-FileHash -LiteralPath "$old\Import\template.json").Hash -ne $order.Request -or
        (Test-Path -LiteralPath "$old\enabled") -or !(Test-Path -LiteralPath "$old\revoked")){
        throw 'Retired evidence mismatch'
    }
    $spent="$base.observed-$challenge"
}
$system=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$admins=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$hash=(Get-FileHash -LiteralPath $serviceImage).Hash.ToLowerInvariant()
if ((!$observe -and (Test-Path "$base.allocated-$challenge")) -or (Test-Path $spent) -or $hash -cne $cut.Image){throw 'Image not approved'}
if ((Get-FileHash -LiteralPath $Request).Hash -ne $RequestHash -or
    (Test-Path $base) -or (Test-Path "$base.retired-$id") -or (!$live -and (Test-Path "$base.retired-*")) -or (Get-Service -Name $names -ErrorAction SilentlyContinue) -or
    (Get-NetFirewallRule -Name "OCFD33-*" -ErrorAction SilentlyContinue)) {throw 'Installation or policy conflict'}
function Set-RoleAccess($path,$readers,$writer) {
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner($admins)
    foreach($sid in $admins,$system) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach($sid in $readers) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    if($writer){$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($writer,'Modify','ContainerInherit,ObjectInherit','None','Allow'))}
    Set-Acl -LiteralPath $path -AclObject $acl
}
function Grant-Query($name,$sid) {
    $raw=(sc.exe sdshow $name|Where-Object {$_ -match '^D:'}).Trim()
    $d=[Security.AccessControl.RawSecurityDescriptor]::new($raw)
    $d.DiscretionaryAcl.InsertAce($d.DiscretionaryAcl.Count,[Security.AccessControl.CommonAce]::new('None','AccessAllowed',4,$sid,$false,$null))
    sc.exe sdset $name $d.GetSddlForm('All')|Out-Null
}
function Confirm-Route([switch]$Narrow) {
    if($live){
        $again=& "$PSScriptRoot/RecoveryRoute.ps1" -Mode Recovery -ServerKey $keyPin
        if(($again|ConvertTo-Json -Compress -Depth 6) -cne ($plan|ConvertTo-Json -Compress -Depth 6)){throw 'Pinned route changed'}
        $profiles=@(Get-NetFirewallProfile -PolicyStore ActiveStore)
        if($profiles.Count -ne 3 -or @($profiles|Where-Object Enabled -ne 'True').Count){throw 'Inactive profile'}
    }elseif($probe35) {
        $again=& "$PSScriptRoot/RecoveryRoute.ps1" -Mode HostedHandshake
        if($again.Destination -cne $plan.Destination -or $again.Control -cne $plan.Control){throw 'DNS changed'}
    }
    if($rules.Count -ne 2+$plan.Blocks.Count){throw 'Incomplete egress policy'}
    $set=Get-NetFirewallRule -PolicyStore ActiveStore -Name "OCFD33-$id-*"
    if($set.Count -ne $rules.Count){throw 'Policy set changed'}
    foreach($rule in $set){
        $key=$rule.Name
        $enabled=if($Narrow -and $key -eq "OCFD33-$id-$sender"){'False'}else{'True'}
        if(!$rules.ContainsKey($key) -or $rule.Enabled -ne $enabled -or $rule.Profile -ne 'Any' -or
            $rule.Action -ne 'Block' -or $rule.Direction -ne 'Outbound' -or
            [Environment]::ExpandEnvironmentVariables(($rule|Get-NetFirewallApplicationFilter).Program) -ne $rules[$key]){
            throw 'Outbound block changed'
        }
        $ports=$rule|Get-NetFirewallPortFilter
        $address=$rule|Get-NetFirewallAddressFilter
        if($key -in "OCFD33-$id-$sender","OCFD33-$id-$issuer"){
            if($ports.Protocol -ne 'Any' -or ($address.RemoteAddress -join ',') -ne 'Any' -or
                ($ports.RemotePort -join ',') -ne 'Any'){throw 'Unrestricted deny required'}
        }else{
            $block=@($plan.Blocks|Where-Object {"OCFD33-$id-$($_.Suffix)" -eq $key})
            if($block.Count -ne 1){throw 'Unknown rule'}
            $filter=$block[0].Filter
            if($ports.Protocol -ne ($filter.Protocol ?? 'Any')){throw 'Unexpected protocol'}
            if(Compare-Object @($filter.RemotePort ?? 'Any') @($ports.RemotePort)){throw 'Unexpected ports'}
            if(Compare-Object @($filter.RemoteAddress ?? 'Any') @($address.RemoteAddress)){throw 'Address range changed'}
        }
    }
}
function Invoke-Pair([string]$phase){
    if($phase -in 'probe','provision','settle'){Confirm-Route -Narrow:($phase -eq 'probe' -or ($live -and $phase -eq 'settle') -or ($probe35 -and $phase -eq 'provision'))}
    foreach ($name in $names) {
        $handle=Get-Service -Name $name
        try { $handle.Start() } finally { $handle.Dispose() }
    }
    if($phase -eq 'settle'){
        $service=Get-CimInstance Win32_Service -Filter "Name='$issuer'"
        $proc=Get-Process -Id $service.ProcessId
        if($proc.Path -ne "$base\$issuer.exe"){throw 'Unexpected issuer'}
        $birth=$proc.StartTime.ToUniversalTime().ToFileTimeUtc()
        $stamp=(Get-FileHash -LiteralPath "$base\policy.json").Hash.ToLowerInvariant()
        $release=[Text.Encoding]::ASCII.GetBytes("$stamp/$($proc.Id)/$birth")
        $handle=[IO.File]::Open($spent,'CreateNew','Write','None')
        try{$handle.Write($release);$handle.Flush($true)}finally{$handle.Dispose()}
        [IO.File]::WriteAllBytes("$base\launch.pending",$release)
        if($env:COLLISION33 -eq 'lost'){
            $peer=Get-CimInstance Win32_Service -Filter "Name='$sender'"
            $child=Get-Process -Id $peer.ProcessId
            if($child.Path -ne "$base\$sender.exe" -or $peer.StartName -ne "NT SERVICE\$sender" -or
                (Get-FileHash -LiteralPath $child.Path).Hash -ne $hash -or (Test-Path "$Request.committed")){
                throw 'Unexpected sender or stale marker'
            }
        }
        [IO.File]::Move("$base\launch.pending","$base\launch")
        if($env:COLLISION33 -eq 'lost'){
            $timer=[Diagnostics.Stopwatch]::StartNew()
            while(!(Test-Path -LiteralPath "$Request.committed")){
                if($child.HasExited -or $timer.Elapsed.TotalSeconds -gt 20){throw 'No synthetic commit'}
                Start-Sleep -Milliseconds 25
            }
            if($child.HasExited -or $child.Id -ne (Get-CimInstance Win32_Service -Filter "Name='$sender'").ProcessId){
                throw 'Service changed'
            }
            $child.Kill()
        }
    }
    $states=@{}
    foreach ($name in $sender,$issuer) {
        $handle=Get-Service -Name $name
        try { $handle.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(100)) } finally { $handle.Dispose() }
        $s=Get-CimInstance Win32_Service -Filter "Name='$name'"
        Write-Output "$phase $name exit $($s.ExitCode) service $($s.ServiceSpecificExitCode)"
        $states[$name]=$s
    }
    foreach ($name in $names) {
        $s=$states[$name]
        if($phase -eq 'settle' -and $env:COLLISION33 -eq 'lost'){
            if($name -eq $issuer -and $s.ServiceSpecificExitCode -ne 34){throw 'Unknown result not held'}
            continue
        }
        if ($phase -in 'probe','provision','settle' -and $s.ExitCode -ne 0) {throw 'Service stopped early'}
        if ($phase -in 'replay','revoked','vault-revoked' -and $s.ExitCode -eq 0) {throw 'Service failed open'}
        if ($phase -eq 'replay' -and $name -eq $issuer -and $s.ServiceSpecificExitCode -ne 32) {throw 'Meter did not reject replay'}
        if ($phase -eq 'vault-revoked' -and $name -eq $sender -and $s.ServiceSpecificExitCode -ne 41){throw 'Vault not revoked'}
        if ($phase -in 'route-changed','revoked' -and $s.ServiceSpecificExitCode -ne 14) {throw 'No revocation evidence'}
    }
}
$sids=@{}
$owned=@()
$rules=@{}
[void](New-Item -ItemType Directory -Path $base)
Set-RoleAccess $base @() $null
$record="$base\ownership.json"
[IO.File]::WriteAllText($record,(@{ID=$id;Image=$hash;directoryPreviouslyAbsent=$true;servicesPreviouslyAbsent=$true;rulesPreviouslyAbsent=$true}|ConvertTo-Json))
try {
    foreach($name in $names) {
        $exe="$base\$name.exe"
        [IO.File]::Copy($serviceImage,$exe,$false)
        if ((Get-FileHash -LiteralPath $exe).Hash -ne $hash){throw 'Image changed'}
        sc.exe create $name binPath= ('"'+$exe+'"') start= demand obj= "NT SERVICE\$name"|Out-Null
        $owned+=$name
        sc.exe sidtype $name unrestricted|Out-Null
        $sids[$name]=([Security.Principal.NTAccount]::new("NT SERVICE\$name")).Translate([Security.Principal.SecurityIdentifier])
        $key="OCFD33-$id-$name"
        [void](New-NetFirewallRule -Name $key -DisplayName $key -Action Block -Direction Outbound -Profile Any -Program $exe)
        $rules[$key]=$exe
        $active=Get-NetFirewallRule -PolicyStore ActiveStore -Name $key
        if ($active.Enabled -ne 'True' -or $active.Action -ne 'Block' -or $active.Direction -ne 'Outbound' -or
            [Environment]::ExpandEnvironmentVariables(($active|Get-NetFirewallApplicationFilter).Program) -ne $exe){throw 'Missing outbound block'}
    }
    $probe35=$env:PROBE35 -eq 'handshake'
    $plan=if($live){& "$PSScriptRoot/RecoveryRoute.ps1" -Mode Recovery -ServerKey $keyPin}
          elseif($probe35){& "$PSScriptRoot/RecoveryRoute.ps1" -Mode HostedHandshake}
          else{& "$PSScriptRoot/RecoveryRoute.ps1" -Pin '192.0.2.33'}
    $exe="$base\$sender.exe"
    foreach($block in $plan.Blocks){
        $key="OCFD33-$id-$($block.Suffix)"
        $filter=$block.Filter
        [void](New-NetFirewallRule -Name $key -DisplayName $key -Action Block -Direction Outbound -Profile Any -Program $exe @filter)
        $rules[$key]=$exe
    }
    [IO.File]::WriteAllText("$base\route.json",($plan|ConvertTo-Json -Depth 6 -Compress))
    $route=(Get-FileHash -LiteralPath "$base\route.json").Hash.ToLowerInvariant()
    Grant-Query $issuer $sids[$sender]
    Grant-Query $sender $sids[$issuer]
    Set-RoleAccess $base @($sids[$issuer],$sids[$sender]) $null
    foreach($area in 'Authority','Vault'){
        $dir=Join-Path $base $area
        [void](New-Item -ItemType Directory -Path $dir)
        $role=if($area -eq 'Authority'){$issuer}else{$sender}
        Set-RoleAccess $dir @() $sids[$role]
        [IO.File]::WriteAllText("$dir\canary",$id)
    }
    foreach($sub in 'journal','witness','slots'){[void](New-Item -ItemType Directory "$base\Authority\$sub")}
    if(!$live){[IO.File]::Copy($Request,"$base\request.json",$false)}
    [void](New-Item -ItemType Directory -Path "$base\Import")
    Set-RoleAccess "$base\Import" @($sids[$issuer]) $null
    if($live){
        if($order.Route -cne $route){throw 'DNS or policy drift'}
        $parts=@('order.json','template.json')
        if(!$observe){$parts+='source35.exe'}
        foreach($part in $parts){
            [IO.File]::Copy("$PSScriptRoot\$part","$base\Import\$part",$false)
            if((Get-FileHash -LiteralPath "$base\Import\$part").Hash -ne $approved[$part]){throw 'Import changed'}
        }
        if($observe){
            [IO.File]::Copy("$old\Import\handoff.json","$base\Import\handoff.json",$false)
            foreach($recordName in 'body-0','body-1','result'){
                [IO.File]::Copy("$old\Authority\isolate-$challenge.$recordName","$base\Import\$recordName",$false)
            }
        }else{
            $exporter="$base\Import\source35.exe"
            & $exporter check
            if($LASTEXITCODE){throw 'Offline source verification failed'}
        }
        $full="OCFD33-$id-$sender"
        $probe=@{Route=$route;Version=35;ID=$id;Image=$hash;Request=$RequestHash;Until=[DateTimeOffset]::UtcNow.AddMinutes(3).ToUnixTimeSeconds()}
        if($observe){$probe.Version=36;$probe.Transfer=$order.HistoryHash}
        [IO.File]::Copy($Request,"$base\request.json",$false)
        [IO.File]::WriteAllText("$base\policy.json",($probe|ConvertTo-Json -Compress))
        [IO.File]::WriteAllText("$base\network-proof",(Get-FileHash "$base\policy.json").Hash.ToLowerInvariant())
        Confirm-Route
        try{
            Disable-NetFirewallRule -Name $full
            Invoke-Pair probe
            Confirm-Route -Narrow
        }finally{Enable-NetFirewallRule -Name $full}
        foreach($item in 'network-proof','request.json','policy.json'){
            [IO.File]::Move("$base\$item","$base\$item.preflight")
        }
        Write-Output 'Paired preflight passed. No HTTP or source debit yet.'
        if($observe){
          $policy=@{Route=$route;Transfer=$order.HistoryHash;Version=36;ID=$id;Image=$hash;Request=$RequestHash;Until=[DateTimeOffset]::UtcNow.AddMinutes(15).ToUnixTimeSeconds()}
          if($policy.Until -gt $order.Until){throw 'Expired observation'}
          [IO.File]::Copy($Request,"$base\request.json",$false)
        }else{
        if(!$Reserve -or !$Dispatch){return}
        Confirm-Route
        & $exporter commit
        if($LASTEXITCODE){throw 'Source release incomplete. Do not retry.'}
        $Transfer="$base\Import\handoff.json"
        $TransferHash=(Get-FileHash -LiteralPath $Transfer).Hash.ToLowerInvariant()
        $cut=Get-Content -LiteralPath $Transfer -Raw|ConvertFrom-Json -AsHashtable
        $RequestHash=(Get-FileHash -LiteralPath "$base\request.json").Hash.ToLowerInvariant()
        if($cut.ID -cne $id -or $cut.Request -cne $RequestHash -or $cut.Image -cne $hash -or
            $cut.After.Requests-$cut.Before.Requests -ne 32 -or $cut.Head.Disposal.Permit.Challenge -cne $challenge){throw 'Unverified source receipt'}
        $policy=@{Route=$route;Transfer=$TransferHash;Version=35;ID=$id;Image=$hash;Request=$RequestHash;Until=$cut.Until}
        }
    }else{
        [IO.File]::Copy($Transfer,"$base\Import\handoff.json",$false)
        $policy=@{Route=$route;Transfer=$TransferHash;Version=33;ID=$id;Image=$hash;Request=$RequestHash;Until=[DateTimeOffset]::UtcNow.AddMinutes(8).ToUnixTimeSeconds()}
    }
    [IO.File]::WriteAllText("$base\policy.json",($policy|ConvertTo-Json -Compress))
    [IO.File]::WriteAllText("$base\provision",(Get-FileHash "$base\policy.json").Hash.ToLowerInvariant())
    if($probe35){
        Confirm-Route
        $full="OCFD33-$id-$sender"
        try {
            Disable-NetFirewallRule -Name $full
            Invoke-Pair provision
            Confirm-Route -Narrow
            Write-Output 'SCM probe passed: issuer denied, sender rejected alternate address and port with WSAEACCES, pinned TLS verified.'
        } finally {
            Enable-NetFirewallRule -Name $full
            Confirm-Route
        }
    } else {Invoke-Pair provision}
    if(!$observe){[IO.File]::Copy("$base\Authority\verification","$base\public.key",$false)}
    Set-RoleAccess "$base\Vault" @($sids[$sender]) $null
    if($observe){
        $summary=Get-Content -LiteralPath "$base\Authority\receipt-summary" -Raw|ConvertFrom-Json
        foreach($i in 0,1){
            $description=$summary.Description[$i]
            if($description -notin 'empty','unrecognized','exists-text','conflict-text','bad-request-text','other-json','metadata-match'){throw 'Unknown classifier'}
            Write-Output "Receipt lane=$i code=$([int]$summary.Codes[$i]) bytes=$([int]$summary.Lengths[$i]) category=$description"
        }
        & "$PSScriptRoot/EnrollRecovery.ps1" -Action Observe35 -Binding $id
    }elseif($live){
        & "$PSScriptRoot/EnrollRecovery.ps1" -Action Pair35 -Binding $id
    }else{
    & "$PSScriptRoot/EnrollRecovery.ps1" -Action Fixture -Binding $id
    & "$PSScriptRoot/EnrollRecovery.ps1" -Action RotateFixture -Binding $id
    }
    Move-Item -LiteralPath "$base\provision" -Destination "$base\enabled"
    if(!$live){
    # No process has been released yet. Losing the waiting issuer must not
    # issue a ticket or write an extra reservation in its protected directory.
    $unused=Get-ChildItem "$base\Authority" -File -Recurse|Sort-Object FullName|Get-FileHash
    $svc=Get-Service -Name $issuer
    try{
        $svc.Start()
        $svc.WaitForStatus('Running',[TimeSpan]::FromSeconds(15))
        $instance=Get-CimInstance Win32_Service -Filter "Name='$issuer'"
        $proc=Get-Process -Id $instance.ProcessId
        if($proc.Path -ne "$base\$issuer.exe" -or $instance.StartName -ne "NT SERVICE\$issuer" -or
            (Get-FileHash -LiteralPath $proc.Path).Hash -ne $hash){throw 'Unexpected process'}
        $proc.Kill()
        $svc.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(15))
    }finally{$svc.Dispose()}
    Move-Item -LiteralPath "$base\route.json" -Destination "$base\route.saved"
    [IO.File]::WriteAllText("$base\route.json",'{}')
    Invoke-Pair route-changed
    Move-Item -LiteralPath "$base\route.json" -Destination "$base\route.rejected"
    Move-Item -LiteralPath "$base\route.saved" -Destination "$base\route.json"
    $still=Get-ChildItem "$base\Authority" -File -Recurse|Sort-Object FullName|Get-FileHash
    if((Compare-Object $unused $still -Property Path,Hash) -or (Test-Path $spent)){throw 'Premature release'}
    }
    if($live){
        Confirm-Route
        try{
            Disable-NetFirewallRule -Name $full
            Invoke-Pair settle
        }finally{Enable-NetFirewallRule -Name $full}
    }else{Invoke-Pair settle}
    if($observe){
        $answer=Get-Content -LiteralPath "$base\Authority\read-result" -Raw|ConvertFrom-Json
        if(!$answer.Observed -or $answer.Lane -notin 0,1 -or $answer.Content -ne 36 -or $answer.Calls -ne 9 -or
            $answer.Recorded -ne 9 -or @(Get-ChildItem "$base\Authority\slots" -File).Count -ne 18){throw 'Incomplete observation'}
        Write-Output "Observation lane=$([int]$answer.Lane) calls=9 bytes=$([int]$answer.Received) content=36"
        return
    }
    $settled=@(Get-ChildItem "$base\Authority" -File -Filter 'isolate-*.result')
    if ($settled.Count -ne 1) {throw 'Missing settlement'}
    $v=Get-Content -LiteralPath $settled[0].FullName -Raw | ConvertFrom-Json
    if($live){
        if($v.Reservation.First -ne $cut.Before.Requests -or $v.Reservation.Slots -ne 32 -or $v.Reservation.Changes -ne $cut.Changes -or
            $v.State -ne 'one-create-one-conflict-observed' -or $v.Winner -notin 0,1 -or $v.Calls -ne 23 -or
            $v.Status[$v.Winner] -notin 200,201 -or $v.Status[1-$v.Winner] -ne 409){throw 'Unresolved. No replay.'}
        Write-Output "Verified winner lane $($v.Winner), HTTP $($v.Status -join '/'), $($v.Calls) calls, $($v.Received) response bytes. Hold retained."
        return
    }
    $slots=16
    if ($v.Reservation.First -ne $cut.Before.Requests -or $v.Reservation.Changes -ne $cut.Changes -or
        $v.Reservation.Slots -ne ($cut.After.Requests-$cut.Before.Requests)) {throw 'Wrong source debit'}
    if ($env:COLLISION33 -eq 'lost'){
        if(!$v.Sent -or $v.Calls -ne 7 -or $v.Status -ne 0 -or $v.State -ne 'unknown' -or
           $v.Reservation.Slots -ne 16 -or $v.Reservation.Changes -ne ($cut.Head.Changes+1)){throw 'Lost receipt was not preserved'}
    } elseif ($env:COLLISION33 -eq 'yes'){
        $slots=32
        if (!$v.Sent -or $v.Calls -ne 23 -or $v.Winner -ne 0 -or $v.State -ne 'one-create-one-conflict-observed' -or
            $v.Reservation.Slots -ne 32 -or $v.Reservation.Upload -ne 72 -or $v.Reservation.Changes -ne ($cut.Head.Changes+2)) {throw 'Invalid paired settlement'}
    } elseif (!$v.Sent -or $v.Status -ne 200 -or $v.Calls -ne 16 -or $v.State -ne 'receipt-and-observation' -or
        $v.Reservation.Slots -ne 16 -or $v.Reservation.Changes -ne ($cut.Head.Changes+1)) {throw 'Incomplete settlement'}
    $before=Get-ChildItem "$base\Authority" -File -Recurse|Sort-Object FullName|Get-FileHash
    Invoke-Pair replay
    & "$PSScriptRoot/EnrollRecovery.ps1" -Action Revoke -Binding $id
    Invoke-Pair vault-revoked
    Move-Item -LiteralPath "$base\enabled" -Destination "$base\revoked"
    Invoke-Pair revoked
    $after=Get-ChildItem "$base\Authority" -File -Recurse|Sort-Object FullName|Get-FileHash
    if((Compare-Object $before $after -Property Path,Hash) -or (Get-ChildItem "$base\Authority\slots" -File).Count -ne (2*$slots)){throw 'Unexpected ledger change'}
} finally {
    if((Get-Content $record -Raw|ConvertFrom-Json).ID -ne $id -or (Get-Item $base).Attributes -band 1024){throw 'Ownership changed'}
    if(Test-Path "$base\enabled"){Move-Item -LiteralPath "$base\enabled" -Destination "$base\revoked"}
    foreach($name in $owned){
        $s=Get-CimInstance Win32_Service -Filter "Name='$name'"
        if($s.PathName -ne ('"'+$base+'\'+$name+'.exe"') -or $s.StartName -ne "NT SERVICE\$name"){throw 'Foreign service'}
        if($s.State -ne 'Stopped'){Stop-Service -Name $name}
        sc.exe delete $name|Out-Null
    }
    if(Test-Path "$base\Vault\enrollment.active"){ & "$PSScriptRoot/EnrollRecovery.ps1" -Action Revoke -Binding $id }
    foreach($key in $rules.Keys){
        $app=Get-NetFirewallRule -Name $key|Get-NetFirewallApplicationFilter
        if([Environment]::ExpandEnvironmentVariables($app.Program) -ne $rules[$key]){throw 'Foreign firewall rule'}
        Remove-NetFirewallRule -Name $key
    }
    foreach($path in "$base\Import","$base\Vault","$base\Authority",$base){
        if(Test-Path $path){Set-RoleAccess $path @() $null}
    }
    Move-Item -LiteralPath $base -Destination "$base.retired-$id"
    if(($owned.Count -and (Get-Service -Name $owned -ErrorAction SilentlyContinue)) -or (Get-NetFirewallRule -Name "OCFD33-$id-*" -ErrorAction SilentlyContinue)){throw 'Cleanup incomplete'}
    if($live){
        if($observe){
            $released=[IO.File]::Exists($spent)
            $paid=[IO.File]::Exists("$base.retired-$id\Authority\read-debit")
            Write-Output "Observation released=$released charged=$paid"
            $audit="$base.retired-$id\Authority\read-result"
            if(Test-Path -LiteralPath $audit){
                $observed=Get-Content -LiteralPath $audit -Raw|ConvertFrom-Json
                Write-Output ("Observation reserved={0} returned={1} bytes={2} content={3} verified={4}" -f
                    [int]$observed.Calls,[int]$observed.Recorded,[int]$observed.Received,
                    [int]$observed.Content,[bool]$observed.Observed)
            }
        }
        $summary="$base.retired-$id\Authority\isolate-$challenge.result"
        if(Test-Path -LiteralPath $summary){
            $receipt=Get-Content -LiteralPath $summary -Raw|ConvertFrom-Json
            Write-Output ("Audit calls={0} bytes={1} laneA={2} laneB={3} winner={4}" -f
                [int]$receipt.Calls,[int]$receipt.Received,[int]$receipt.Status[0],[int]$receipt.Status[1],[int]$receipt.Winner)
        }
        Write-Output 'Owned services and rules retired.'
    }
}
