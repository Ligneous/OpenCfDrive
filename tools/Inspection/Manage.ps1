#Requires -Version 7.4
#Requires -RunAsAdministrator
# Administrative, one active inspection per install. Only the installer owns
# policy and code. An ordinary interactive user never needs the install token.
param([Parameter(Mandatory)][ValidateSet('Install','Revoke','Remove','Check','FinishFixture')][string]$Action,
      [string]$Package,[string]$ManifestHash,[switch]$Fixture,[string]$Delegation,[string]$GrantHash,
      [string]$ReaderSid,[string]$LocalRoot)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
trap {
    # Surface only the failing command location to a non-interactive installer.
    [Console]::Error.WriteLine("Deployment refused at line $($_.InvocationInfo.ScriptLineNumber)")
    exit (10000 + $_.InvocationInfo.ScriptLineNumber)
}
$base=Join-Path $env:ProgramFiles 'OpenCfDrive.Inspection29'
$hostName='OCFDInspection29'
$issuerName='OCFDInspectionIssuer29'
$exe="$base\Host\InspectionHost.exe"
$readerExe="$base\Reader\InspectionReader.exe"
$admins=[Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system=[Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$marker="$base\installed.json"
function Set-Access($path,$readers,$writer) {
    $acl=[Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner($admins)
    foreach ($principal in $admins,$system) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))
    }
    foreach ($principal in $readers) {
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($principal,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow'))
    }
    if ($writer) { $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($writer,'Modify','ContainerInherit,ObjectInherit','None','Allow')) }
    Set-Acl -LiteralPath $path -AclObject $acl
}
function Set-Launcher($service,$sid) {
    $old=(sc.exe sdshow $service | Where-Object {$_ -match '^D:'}).Trim()
    if (!$old) { throw 'Unknown service descriptor' }
    $descriptor=[Security.AccessControl.RawSecurityDescriptor]::new($old)
    $descriptor.DiscretionaryAcl.InsertAce($descriptor.DiscretionaryAcl.Count,[Security.AccessControl.CommonAce]::new(
        'None','AccessAllowed',20,[Security.Principal.SecurityIdentifier]::new($sid),$false,$null))
    sc.exe sdset $service $descriptor.GetSddlForm('All') | Out-Null
}
function Write-Policy($path,$value) { [IO.File]::WriteAllText($path,($value | ConvertTo-Json -Depth 5 -Compress)) }
function Stop-Owned {
    if (!(Test-Path $marker) -or ((Get-Item $base).Attributes -band 1024)) { throw 'No owned deployment' }
    $owner=Get-Content $marker -Raw | ConvertFrom-Json
    if ($owner.id -notmatch '^[a-f0-9]{32}$' -or $owner.prefix -ne "OCFD29-$($owner.id)") { throw 'Foreign ownership' }
    if (Test-Path "$base\enabled") { Move-Item -LiteralPath "$base\enabled" -Destination "$base\revoked" }
    foreach ($name in $hostName,$issuerName) {
        $service=Get-CimInstance Win32_Service -Filter "Name='$name'"
        if (!$service) { continue }
        $role=if($name -eq $hostName){'broker'}else{'issuer'}
        if ($service.PathName -ne ('"'+$exe+'" '+$role) -or $service.StartName -ne "NT SERVICE\$name") { throw 'Foreign service' }
        if ($service.State -ne 'Stopped') { Stop-Service -Name $name -ErrorAction Stop }
        if ($Action -eq 'Remove') { sc.exe delete $name | Out-Null }
    }
    if ($Action -eq 'Remove') {
        foreach ($rule in Get-NetFirewallRule -Name "$($owner.prefix)-*" -ErrorAction SilentlyContinue) {
            if ($rule.Name.Substring($owner.prefix.Length+1) -notin 'Reader','Fixture','Outside','Ports','UDP','Issuer' -or
                [Environment]::ExpandEnvironmentVariables(($rule | Get-NetFirewallApplicationFilter).Program) -notin $exe,$readerExe) { throw 'Foreign program rule' }
            Remove-NetFirewallRule -Name $rule.Name
        }
        # Leave all evidence and encrypted material offline. Never recursively
        # delete a tree containing reports or service-writable files.
        foreach ($folder in 'Private','Vault','Challenges','Issuer') {
            $owned=Join-Path $base $folder
            if (Test-Path -LiteralPath $owned) {
                if ((Get-Item -LiteralPath $owned).Attributes -band 1024) { throw 'Unsafe state' }
                Set-Access $owned @() $null
            }
        }
        Set-Access $base @() $null
        Move-Item -LiteralPath $base -Destination "$base.retired-$($owner.id)"
    }
}
if ($Action -in 'Remove','Revoke') { Stop-Owned; return }
if ($Action -eq 'Check') {
    Get-Service -Name $hostName,$issuerName | Select-Object Name,Status
    return
}
function Complete-Fixture {
    $rsa=[Security.Cryptography.RSA]::Create()
    try {
        $n=0
        $rsa.ImportSubjectPublicKeyInfo([IO.File]::ReadAllBytes("$base\Private\public.der"),[ref]$n)
        if ($rsa.KeySize -ne 3072) { throw 'Key size' }
        $value=[Security.Cryptography.RandomNumberGenerator]::GetBytes(32)
        $fp=[IO.File]::Open("$base\Vault\secret",'CreateNew','Write','None')
        try { $fp.Write($rsa.Encrypt($value,[Security.Cryptography.RSAEncryptionPadding]::OaepSHA256)); $fp.Flush($true) }
        finally { $fp.Dispose() }
    } finally { if($value){[Array]::Clear($value,0,$value.Length)}; $rsa.Dispose() }
    [void](New-Item -ItemType File "$base\enabled")
}
if ($Action -eq 'FinishFixture') {
    $owner=Get-Content $marker -Raw|ConvertFrom-Json
    $s=Get-Content "$base\scope.json" -Raw|ConvertFrom-Json
    if (!$s.Fixture -or $s.Binding -ne $owner.id -or $owner.prefix -ne "OCFD29-$($owner.id)" -or
        !(Test-Path "$base\initialize") -or (Test-Path "$base\revoked") -or (Test-Path "$base\enabled") -or
        $s.BrokerHash -ne (Get-FileHash $exe).Hash -or $s.ReaderHash -ne (Get-FileHash $readerExe).Hash -or
        $s.BrokerModule -ne (Get-FileHash "$base\Host\InspectionHost.dll").Hash -or
        $s.ReaderModule -ne (Get-FileHash "$base\Reader\InspectionReader.dll").Hash -or
        (Get-Service $hostName).Status -ne 'Stopped' -or !(Test-Path "$base\Private\key.dpapi") -or
        !(Test-Path "$base\Private\public.der")) { throw 'Not a recoverable fixture' }
    foreach ($kind in 'Reader','Fixture') {
        if ((Get-NetFirewallRule -PolicyStore ActiveStore -Name "$($owner.prefix)-$kind").Enabled -ne 'True') { throw 'Inactive rule' }
    }
    Move-Item -LiteralPath "$base\initialize" -Destination "$base\initialized"
    Complete-Fixture
    return
}
if (Test-Path $base) { throw 'Prior installation or incomplete setup' }
if (Get-Service -Name $hostName,$issuerName -ErrorAction SilentlyContinue) { throw 'Service name occupied' }
if ((Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { !$_.Enabled })) { throw 'Active firewall required' }
if ($ManifestHash -notmatch '^[0-9A-F]{64}$' -or (Get-FileHash "$Package\manifest.json").Hash -ne $ManifestHash) { throw 'Unknown release' }
$manifest=[IO.File]::ReadAllBytes("$Package\manifest.json")
if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($manifest)) -ne $ManifestHash) { throw 'Changed manifest' }
$files=[Text.Encoding]::UTF8.GetString($manifest) | ConvertFrom-Json
$reader=[Security.Principal.SecurityIdentifier]::new($ReaderSid)
if (!$Fixture -and $reader.Value -notmatch '^S-1-5-21-') { throw 'Interactive user required' }
if ($Fixture) {
    $id=[Guid]::NewGuid().ToString('N')
    $LocalRoot="$base\Sample"
    $grant=@{Binding=$id; Until=[DateTimeOffset]::UtcNow.AddHours(1).ToUnixTimeSeconds(); Limit=32; Remaining=500
        Account=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::ASCII.GetBytes('synthetic')))
        Email='inspection@example.invalid'; Mount='primary'; Root='/ocfd-lab-synthetic/review/例/example'
        ApprovedRoot='/ocfd-lab-synthetic/review'; ListingSlots=4
        Addresses=@('192.0.2.1'); Restricted=@(); Anchor='0'*64}
} else {
    if ($GrantHash -notmatch '^[0-9A-F]{64}$' -or (Get-FileHash $Delegation).Hash -ne $GrantHash) { throw 'No reserved delegation' }
    $payload=[IO.File]::ReadAllBytes($Delegation)
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($payload)) -ne $GrantHash) { throw 'Delegation changed' }
    $grant=[Text.Encoding]::UTF8.GetString($payload)|ConvertFrom-Json
    $id=$grant.Binding
    $legacy = $grant.Root -cmatch '^/ocfd-lab-[0-9a-f]{32}/library23/.+'
    if ($grant.PSObject.Properties['ApprovedRoot']) {
        $anchor = $grant.ApprovedRoot
        $legacy = $anchor -is [string] -and $anchor -cmatch '^/ocfd-lab-[0-9a-f]{32}/[^/].*' -and
            ($grant.Root.Equals($anchor,[StringComparison]::Ordinal) -or $grant.Root.StartsWith($anchor+'/',[StringComparison]::Ordinal))
    }
    if ($id -notmatch '^[0-9a-f]{32}$' -or !$legacy -or
        $grant.Until -le [DateTimeOffset]::UtcNow.ToUnixTimeSeconds() -or $grant.Until -gt [DateTimeOffset]::UtcNow.AddHours(24).ToUnixTimeSeconds() -or
        $grant.Remaining -lt 500 -or $grant.Limit -notin (1..480) -or $grant.Package -ne $ManifestHash -or
        $LocalRoot -ne $grant.LocalRoot -or $ReaderSid -ne $grant.ReaderSid) { throw 'Delegation mismatch' }
}
$prefix="OCFD29-$id"
if ((Test-Path "$base.retired-$id") -or (Get-NetFirewallRule -Name "$prefix-*" -ErrorAction SilentlyContinue)) { throw 'Already issued' }
[void](New-Item -ItemType Directory -Path $base)
Set-Access $base @() $null
Write-Policy $marker @{prefix=$prefix;id=$id;servicesPreviouslyAbsent=$true;directoryPreviouslyAbsent=$true;rulesPreviouslyAbsent=$true}
foreach ($role in 'Reader','Host','Enroll','Private','Vault','Reports','Challenges','Issuer') { [void](New-Item -ItemType Directory "$base\$role") }
foreach ($entry in $files) {
    if ($entry.path -match '\.\.' -or $entry.path -notmatch '^(Host|Reader|Enroll)/[a-z0-9_.-]+\.(exe|json|dll)$') { throw 'Unexpected package member' }
    $dst=Join-Path $base $entry.path
    [IO.File]::Copy((Join-Path $Package $entry.path),$dst,$false)
    if ((Get-FileHash $dst).Hash -ne $entry.hash) { throw 'Package mismatch' }
}
foreach ($name in $hostName,$issuerName) {
    $role=if ($name -eq $hostName){'broker'}else{'issuer'}
    sc.exe create $name binPath= ('"'+$exe+'" '+$role) start= demand obj= "NT SERVICE\$name" | Out-Null
    sc.exe sidtype $name unrestricted | Out-Null
}
$broker=([Security.Principal.NTAccount]::new("NT SERVICE\$hostName")).Translate([Security.Principal.SecurityIdentifier])
$issuer=([Security.Principal.NTAccount]::new("NT SERVICE\$issuerName")).Translate([Security.Principal.SecurityIdentifier])
Set-Launcher $hostName $reader.Value
Set-Launcher $issuerName $broker.Value
Set-Access $base @($reader,$broker,$issuer) $null
Set-Access "$base\Enroll" @() $null
Set-Access "$base\Host" @($broker,$issuer) $null
Set-Access "$base\Reader" @($reader) $null
Set-Access "$base\Private" @() $broker
Set-Access "$base\Vault" @($broker) $null
Set-Access "$base\Challenges" @($issuer) $broker
Set-Access "$base\Issuer" @($broker) $issuer
Set-Access "$base\Reports" @() $reader
if ($Fixture) {
    [void](New-Item -ItemType Directory $LocalRoot)
    [IO.File]::WriteAllText("$LocalRoot\example.txt",'abc')
}
if ($LocalRoot -notmatch '^[a-z]:\\' -or $LocalRoot -ne [IO.Path]::GetFullPath($LocalRoot) -or
    (Get-Item -LiteralPath $LocalRoot).Attributes -band 1024) { throw 'Unsafe scope' }
$serial=(Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$($LocalRoot.Substring(0,2))'").VolumeSerialNumber
$fid=fsutil.exe file queryFileID $LocalRoot
if ($fid -notmatch '0x[0-9a-f]*([0-9a-f]{16})') { throw 'Unknown directory identity' }
$identity="$serial-$($Matches[1])".ToUpperInvariant()
if (!$Fixture -and $identity -ne $grant.VolumeId) { throw 'Volume changed' }
Write-Policy "$base\Vault\grant.json" $grant
$policy=@{Binding=$id;Until=$grant.Until;ReaderSid=$reader.Value;BrokerSid=$broker.Value;WitnessSid=$issuer.Value
    ReaderModule=(Get-FileHash ([IO.Path]::ChangeExtension($readerExe,'dll'))).Hash
    BrokerModule=(Get-FileHash ([IO.Path]::ChangeExtension($exe,'dll'))).Hash
    ReaderHash=(Get-FileHash $readerExe).Hash;BrokerHash=(Get-FileHash $exe).Hash;GrantHash=(Get-FileHash "$base\Vault\grant.json").Hash
    Limit=$grant.Limit;Portable=$false;Root=$LocalRoot;VolumeId=$identity;Cloud='Authorized subtree';Fixture=[bool]$Fixture}
Write-Policy "$base\scope.json" $policy
function Add-Block($label,$program,$fields) {
    $key="$prefix-$label"
    [void](New-NetFirewallRule -Name $key -DisplayName $key -Action Block -Direction Outbound -Profile Any -Program $program @fields)
    if ((Get-NetFirewallRule -PolicyStore ActiveStore -Name $key).Enabled -ne 'True') { throw 'Inactive policy' }
}
Add-Block Reader $readerExe @{}
if ($Fixture) { Add-Block Fixture $exe @{} }
# Install the same address/port filters against a documentation address in
# the fixture. The extra all-traffic block remains active for that run.
if ($grant.Addresses.Count -ne 1) { throw 'No route' }
& {
    $ip=[Net.IPAddress]::Parse($grant.Addresses[0])
    if ($ip.AddressFamily -ne 'InterNetwork' -or $grant.Addresses.Count -ne 1) { throw 'Expected a single IPv4 endpoint' }
    if (!$Fixture -and $ip -notin [Net.Dns]::GetHostAddresses('app.koofr.net')) { throw 'Address binding changed' }
    $octets=$ip.GetAddressBytes()
    if ($octets[3] -in 0,255) { throw 'Cannot represent endpoint complement' }
    $head=$octets[0..2] -join '.'
    Add-Block Outside $exe @{RemoteAddress=@("0.0.0.1-$head.$($octets[3]-1)","$head.$($octets[3]+1)-255.255.255.254","::/1","8000::/1")}
    Add-Block Ports $exe @{Protocol='TCP';RemotePort=@('1-442','444-65535')}
    Add-Block UDP $exe @{Protocol='UDP'}
    Add-Block Issuer $exe @{Service=$issuerName}
}
[void](New-Item -ItemType File "$base\initialize")
# The one-shot key generator can stop before Start-Service observes Running.
$setupService=Get-Service $hostName
$setupService.Start()
(Get-Service $hostName).WaitForStatus('Stopped',[TimeSpan]::FromSeconds(30))
if (!(Test-Path "$base\Private\public.der")) { throw 'Service key unavailable' }
Move-Item -LiteralPath "$base\initialize" -Destination "$base\initialized"
if (!$Fixture) {
    $ui=Start-Process -FilePath "$base\Enroll\InspectionEnroll.exe" -WorkingDirectory "$base\Enroll" -Wait -PassThru
    if ($ui.ExitCode -ne 0 -or !(Test-Path "$base\Vault\secret")) { throw 'Enrollment incomplete' }
    [void](New-Item -ItemType File "$base\enabled")
    return
}
Complete-Fixture
