#requires -Version 7.4
# Offline build only. Never inspect a user's credential, grants or service configuration.
[CmdletBinding()]
param(
    [ValidatePattern('\Arecall19(?:-[a-z0-9]+)?\z')]
    [string]$BuildName = 'recall19'
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot/../..").Path
$out = Join-Path $repo "artifacts/$BuildName"
$provider = Join-Path $out 'provider'
$tools = Join-Path $repo 'artifacts/go-contract-1275'
$client = Join-Path $out 'app/OpenCfDriveNativeLab'
$metadata = Join-Path $repo 'artifacts/LocalAcceptance17/metaread.exe'
foreach ($p in @("$repo/artifacts", $out, "$out/app", "$client.exe", "$client.dll", $tools, $metadata)) {
    if ((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Unexpected redirection.'
    }
}
if ((Test-Path -LiteralPath $provider) -or (Test-Path -LiteralPath "$out/provider-build")) {
    throw 'Use a fresh review build.'
}
function Get-PinnedDigest([string]$path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant()
}
$pin = Get-PinnedDigest $metadata
$exe = Get-PinnedDigest "$client.exe"
$dll = Get-PinnedDigest "$client.dll"
$env:GOPATH = "$tools/deps"
$env:GOROOT = "$tools/go"
$env:GOCACHE = "$repo/artifacts/provider19cache"
$env:GOENV = 'off'
$env:GOPROXY = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOWORK = 'off'
$env:GOFLAGS = ''
$env:CGO_ENABLED = '0'
$env:DOTNET_CLI_HOME = "$repo/artifacts/cli"
$env:NUGET_PACKAGES = "$repo/artifacts/packages"
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
New-Item -Path $provider -ItemType Directory | Out-Null
Push-Location -LiteralPath "$repo/tools/KoofrContract"
try {
    $go = "$tools/go/bin/go.exe"
    & $go test -mod=readonly -count=1 -tags rangeread ./cmd/objectread
    & $go vet -mod=readonly -tags rangeread ./cmd/objectread
    & $go build -mod=readonly -trimpath -buildvcs=false -tags rangeread -o "$provider/providerread.exe" ./cmd/objectread
    $image = Get-PinnedDigest "$provider/providerread.exe"
    dotnet publish "$repo/tools/MetadataVault/MetadataVault.csproj" -c Release -o $provider `
        --artifacts-path "$out/provider-build" -p:NuGetAudit=false "-p:CollectorDigest=$pin" `
        "-p:ReaderDigest=$exe" "-p:ReaderLibraryDigest=$dll" "-p:ProviderDigest=$image"
    & "$provider/MetadataVault.exe" --check
    if ($exe -ne (Get-PinnedDigest "$client.exe") -or $dll -ne (Get-PinnedDigest "$client.dll") -or
        $image -ne (Get-PinnedDigest "$provider/providerread.exe")) { throw 'Review images changed.' }
    $files = Get-ChildItem -LiteralPath $provider -File -Force
    $files | ForEach-Object { "$(Get-PinnedDigest $_.FullName)  $($_.Name)" } |
        Set-Content -LiteralPath "$out/provider.sha256" -Encoding utf8
    Write-Host 'Offline checks passed. No authorization created.'
} finally {
    Pop-Location
}
