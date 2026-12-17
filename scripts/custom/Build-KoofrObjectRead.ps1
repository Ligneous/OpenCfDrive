#requires -Version 7.4
# Build a pinned offline-first package from committed files with cached modules.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Revision,
    [string]$Go = 'go.exe',
    [switch]$EmptyDiagnostic
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ((git -C $repo rev-parse "$Revision^{commit}") -cne $Revision) { throw 'Use a full commit ID.' }
$env:GOENV = 'off'
$env:GOWORK = 'off'
$env:GOTOOLCHAIN = 'local'
$env:GOPROXY = 'off'
$env:GOEXPERIMENT = $env:GOFLAGS = ''
$env:CGO_ENABLED = '0'
$env:GOAMD64 = 'v1'
$env:GOOS = 'windows'
$env:GOARCH = 'amd64'
$Go = (Get-Command $Go -CommandType Application).Source
if ((& $Go version) -cne 'go version go1.27.5 windows/amd64') { throw 'Use Go 1.27.5 windows/amd64.' }

function New-ObjectArchive([string]$Source, [string]$Destination) {
    $paths = [IO.Directory]::GetFiles($Source, '*', 'AllDirectories')
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    $zip = [IO.Compression.ZipFile]::Open($Destination,'Create')
    try {
        foreach ($path in $paths) {
            $relative = [IO.Path]::GetRelativePath($Source,$path).Replace('\','/')
            $entry = $zip.CreateEntry($relative,[IO.Compression.CompressionLevel]::NoCompression)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
            $entry.ExternalAttributes = 0
            $stream = $entry.Open()
            try { $stream.Write([IO.File]::ReadAllBytes($path)) } finally { $stream.Dispose() }
        }
    } finally { $zip.Dispose() }
}

$dir = (New-Item -ItemType Directory -Path (Join-Path $repo ('artifacts/object-' + [guid]::NewGuid().ToString('N')))).FullName
$name = if ($EmptyDiagnostic) { 'Empty-info' } else { 'Object-read' }
$tag = if ($EmptyDiagnostic) { 'objectdiag' } else { 'objectread' }
$package = (New-Item -ItemType Directory -Path (Join-Path $dir $name)).FullName
$src = Join-Path $dir 'source'
git -C $repo -c core.autocrlf=false archive --format=zip -o "$dir/commit.zip" $Revision -- tools/KoofrContract/cmd/objectread tools/KoofrContract/internal/catalog tools/KoofrContract/internal/strict tools/KoofrContract/go.mod tools/KoofrContract/go.sum scripts/custom/Invoke-KoofrObjectRead.ps1 scripts/custom/Build-KoofrObjectRead.ps1 docs/custom/object-read.md
Expand-Archive -LiteralPath "$dir/commit.zip" -DestinationPath $src
New-ObjectArchive $src "$package/source.zip"
Push-Location "$src/tools/KoofrContract"
try {
    & $Go mod verify
    & $Go build -mod=readonly -buildvcs=false -trimpath -tags $tag -o "$package/$tag.exe" ./cmd/objectread
} finally { Pop-Location }
$template = [IO.File]::ReadAllText("$src/scripts/custom/Invoke-KoofrObjectRead.ps1")
$script = 'Invoke-KoofrObjectRead.ps1'
if ($EmptyDiagnostic) {
    $script = 'Invoke-KoofrEmptyInfo.ps1'
    $template = $template.Replace('objectread.exe','objectdiag.exe').Replace('Object-read digest','Empty-info digest').Replace('OBJECT-READ','EMPTY-INFO')
    if (!$template.Contains('EMPTY-INFO ONCE') -or !$template.Contains('objectdiag.exe')) { throw 'Unexpected launcher.' }
}
$launcher = $template.Replace('__OBJECTREAD__',(Get-FileHash "$package/$tag.exe").Hash)
[IO.File]::WriteAllText("$package/$script",$launcher.Replace("`r`n","`n"))
[IO.File]::WriteAllText("$package/COMMIT","$Revision`n")
$bundle = Join-Path $dir "$name.zip"
New-ObjectArchive $package $bundle
Get-ChildItem $package -File | Get-FileHash | Select-Object Hash,@{n='Name';e={Split-Path $_.Path -Leaf}}
Get-FileHash $bundle | Select-Object Hash,@{n='Name';e={Split-Path $_.Path -Leaf}}
Write-Output $bundle
