param([Parameter(Mandatory)][string]$Destination,[switch]$TestProbes)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
if (Test-Path $Destination) { throw 'Use a fresh package directory' }
$entries=foreach ($name in 'Reader','Host','Enroll') {
    dotnet publish "$PSScriptRoot/$name" -c Release -r win-x64 --self-contained false -p:ManagedInspection=true "-p:DeploymentCheck=$([bool]$TestProbes)" -p:DebugType=embedded -p:NuGetAudit=false -o "$Destination/$name" | Out-Host
    Get-ChildItem -LiteralPath "$Destination/$name" -File | Where-Object Extension -in '.dll','.json','.exe' | ForEach-Object {
        @{path="$name/$($_.Name)";hash=(Get-FileHash $_.FullName).Hash}
    }
}
[IO.File]::WriteAllText("$Destination/manifest.json",($entries|ConvertTo-Json -Compress))
(Get-FileHash "$Destination/manifest.json").Hash
