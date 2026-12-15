#requires -Version 7.4
# Package a reviewed commit using an existing Go toolchain, cache and official archive.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [Parameter(Mandatory)][string]$RcloneArchive,
    [string]$Go = 'go.exe'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$env:GOENV = 'off'
$env:GOWORK = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOPROXY = 'off'
$env:GOEXPERIMENT = $env:GOFLAGS = ''
$env:CGO_ENABLED = '0'
$env:GOAMD64 = 'v1'
$Go = (Get-Command $Go -CommandType Application).Source
if ((& $Go version) -cne 'go version go1.27.5 windows/amd64') { throw 'Use Go 1.27.5 windows/amd64.' }
$zip = (Resolve-Path -LiteralPath $RcloneArchive).Path
if ((Get-FileHash -LiteralPath $zip).Hash -ne 'DD427474E0CDB8BF1461C742340C893F153EC7BEDE92E5C1C80659248EC1DFA8') { throw 'Unexpected distribution.' }
$dir = (New-Item -ItemType Directory -Path (Join-Path $repo ('artifacts/readgate-' + [guid]::NewGuid().ToString('N')))).FullName
$package = (New-Item -ItemType Directory -Path (Join-Path $dir 'B-read')).FullName
$source = Join-Path $package 'source.zip'
git -C $repo -c core.autocrlf=false archive --format=zip -o $source $Revision -- tools/KoofrContract scripts/custom/Invoke-KoofrReadGate.ps1 scripts/custom/Build-KoofrReadGate.ps1 docs/custom/koofr.md
if ($LASTEXITCODE) { throw 'Source archive failed.' }
Expand-Archive -LiteralPath $source -DestinationPath (Join-Path $dir 'source')
$dist = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    $entry = $dist.GetEntry('rclone-v1.76.1-windows-amd64/rclone.exe')
    [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,(Join-Path $package 'rclone.exe'))
} finally { $dist.Dispose() }
if ((Get-FileHash (Join-Path $package 'rclone.exe')).Hash -ne 'A85E45EA173C71FBA29698C784A2AF6173A3BAAFC522E67B409C3DE6C4AD80C7') { throw 'Unexpected executable.' }
Push-Location (Join-Path $dir 'source/tools/KoofrContract')
try {
    & $Go mod verify
    if ($LASTEXITCODE) { throw 'Module checks failed.' }
    foreach ($tool in 'collect','readgate') {
        $flags = @('build','-mod=readonly','-buildvcs=false','-trimpath')
        if ($tool -eq 'collect') { $flags += @('-tags','bread') }
        & $Go @flags -o (Join-Path $package "$tool.exe") "./cmd/$tool"
        if ($LASTEXITCODE) { throw 'Build failed.' }
    }
} finally { Pop-Location }
$template = Get-Content -LiteralPath (Join-Path $dir 'source/scripts/custom/Invoke-KoofrReadGate.ps1') -Raw
$launcher = $template.Replace('__COLLECT__',(Get-FileHash "$package/collect.exe").Hash).Replace('__READGATE__',(Get-FileHash "$package/readgate.exe").Hash)
[IO.File]::WriteAllText("$package/Invoke-KoofrReadGate.ps1",$launcher.Replace("`r`n","`n"))
Set-Content -LiteralPath "$package/COMMIT" -Value $Revision -Encoding ascii
$bundle = Join-Path $dir 'B-read.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($package,$bundle)
Get-ChildItem $package -File | Get-FileHash | Select-Object Hash,@{n='Name';e={Split-Path $_.Path -Leaf}}
Get-FileHash $bundle | Select-Object Hash,@{n='Name';e={'B-read.zip'}}
Write-Output $bundle
