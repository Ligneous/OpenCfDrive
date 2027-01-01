#Requires -Version 7.4
# Compile either an offline preview or a fixed service route. This script
# never changes policy. A client cannot provide a host, URL or proxy.
param([string]$Pin,[ValidateSet('Preview','HostedHandshake','Recovery')][string]$Mode='Preview')
$ErrorActionPreference='Stop'
function Resolve-Route35([string]$name){
    $addresses=@([Net.Dns]::GetHostAddresses($name)|Where-Object AddressFamily -eq InterNetwork|ForEach-Object IPAddressToString|Sort-Object -Unique)
    if(!$addresses.Count){throw 'No IPv4 destination'}
    $ip=$addresses[0]
    if($ip -match '^(0|10|127|169\.254|172\.(1[6-9]|2\d|3[01])|192\.168|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])|19[28]\.0|198\.(18|19|51)|203\.0\.113)\.' -or
        [int]$ip.Split('.')[0] -ge 224){throw 'Non-public destination'}
    $ip
}
$control=''
if($Mode -ne 'Preview'){
    if($Pin){throw 'No caller-selected destination'}
    if($Mode -eq 'HostedHandshake'){
        if($env:LAB_RUNNER -ne 'github-hosted' -or $env:GITHUB_EVENT_NAME -ne 'pull_request'){throw 'Hosted PR only'}
        $Pin=Resolve-Route35 'github.com'
        $control=Resolve-Route35 'api.github.com'
        if($Pin -eq $control){throw 'Control overlaps destination'}
    }else{
        $Pin=Resolve-Route35 'app.koofr.net'
    }
}
$ip=[Net.IPAddress]::Parse($Pin)
if($ip.AddressFamily -ne 'InterNetwork' -or $ip.ToString() -cne $Pin -or
    ($Mode -eq 'Preview' -and ($Pin -cnotmatch '^(192\.0\.2|198\.51\.100|203\.0\.113)\.[1-9][0-9]{0,2}$' -or $Pin.EndsWith('.255')))){
    throw 'Only an offline documentation address is accepted'
}
# Do not add an allow rule. Existing block policy must continue to win.
$edges=foreach($delta in -1,1){
    $bytes=$ip.GetAddressBytes()
    for($i=3;$i -ge 0;$i--){
        $v=[int]$bytes[$i]+$delta
        $bytes[$i]=[byte]($v -band 255)
        if($v -ge 0 -and $v -le 255){break}
    }
    [Net.IPAddress]::new($bytes).ToString()
}
[ordered]@{
    Schema=34
    Destination=$Pin
    Transport='tcp4'
    Port=443
    Control=$control
    Mode=if($Mode -eq 'Preview'){'PreviewWithAllOutboundDenied'}else{$Mode}
    Blocks=@(
        [ordered]@{Suffix='before';Filter=@{RemoteAddress="0.0.0.0-$($edges[0])"}}
        [ordered]@{Suffix='after';Filter=@{RemoteAddress="$($edges[1])-255.255.255.255"}}
        [ordered]@{Suffix='v6';Filter=@{RemoteAddress=@('::/1','8000::/1')}}
        [ordered]@{Suffix='other-tcp';Filter=@{Protocol='TCP';RemotePort=@('1-442','444-65535')}}
        [ordered]@{Suffix='udp';Filter=@{Protocol='UDP'}}
        [ordered]@{Suffix='icmp';Filter=@{Protocol='ICMPv4'}}
    )
}
