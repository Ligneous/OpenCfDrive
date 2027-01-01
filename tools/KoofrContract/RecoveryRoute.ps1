#Requires -Version 7.4
# Offline compilation only. Accept a literal TEST-NET address, never a hostname,
# URL, interface name, proxy or a destination learned from the requesting client.
param([Parameter(Mandatory)][string]$Pin)
$ErrorActionPreference='Stop'
$ip=[Net.IPAddress]::Parse($Pin)
if($ip.AddressFamily -ne 'InterNetwork' -or $ip.ToString() -cne $Pin -or
    $Pin -cnotmatch '^(192\.0\.2|198\.51\.100|203\.0\.113)\.[1-9][0-9]{0,2}$' -or $Pin.EndsWith('.255')){
    throw 'Only an offline documentation address is accepted'
}
# Do not add an allow rule. Existing block policy must continue to win.
$edges=foreach($delta in -1,1){
    $bytes=$ip.GetAddressBytes()
    $bytes[3]=[byte]($bytes[3]+$delta)
    [Net.IPAddress]::new($bytes).ToString()
}
[ordered]@{
    Schema=34
    Destination=$Pin
    Transport='tcp4'
    Port=443
    Mode='PreviewWithAllOutboundDenied'
    Blocks=@(
        [ordered]@{Suffix='before';Filter=@{RemoteAddress="0.0.0.0-$($edges[0])"}}
        [ordered]@{Suffix='after';Filter=@{RemoteAddress="$($edges[1])-255.255.255.255"}}
        [ordered]@{Suffix='v6';Filter=@{RemoteAddress=@('::/1','8000::/1')}}
        [ordered]@{Suffix='other-tcp';Filter=@{Protocol='TCP';RemotePort=@('1-442','444-65535')}}
        [ordered]@{Suffix='udp';Filter=@{Protocol='UDP'}}
        [ordered]@{Suffix='icmp';Filter=@{Protocol='ICMPv4'}}
    )
}
