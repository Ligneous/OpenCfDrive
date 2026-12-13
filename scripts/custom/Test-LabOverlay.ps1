#requires -Version 7.4
# Build and test a committed snapshot only. Never launch or install a client.
[CmdletBinding()]
param(
    [string]$Revision = 'HEAD',
    [switch]$KeepBuild
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$base = '2a43eafe0e624cd0015e7ec28cdb5232c8ba2c24'
$layer = '481cb9c491eda74a9c7bbce14ea4b39b198438e3'
Push-Location -LiteralPath $repo
try {
    if (git status --porcelain) { throw 'Commit the reviewed feature first. Dirty trees are not included.' }
    $commit = git rev-parse --verify --end-of-options "$Revision^{commit}"
    git merge-base --is-ancestor $base $commit
    git merge-base --is-ancestor $base $layer
    if (git ls-tree $commit -- OpenCfDrive.Core/ProductIdentity.cs tests/CustomIdentity) {
        throw 'Expected a product snapshot without lab identity.'
    }
    $relative = "artifacts/lab-$([guid]::NewGuid().ToString('N'))"
    git check-ignore -q -- "$relative/probe"
    $artifacts = Join-Path $repo artifacts
    if (!(Test-Path -LiteralPath $artifacts)) { New-Item -ItemType Directory -Path $artifacts | Out-Null }
    if ((Get-Item -LiteralPath $artifacts -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Redirected artifacts directory.'
    }
    $run = Join-Path $repo $relative
    New-Item -ItemType Directory -Path $run | Out-Null
    $temp = Join-Path $run scratch
    $src = Join-Path $temp src
    New-Item -ItemType Directory -Path $temp | Out-Null
    Write-Host "Product $commit with lab $layer. Results in $relative"
    try {
        git archive --format=zip "--output=$temp/product.zip" $commit
        [IO.Compression.ZipFile]::ExtractToDirectory("$temp/product.zip", $src)
        git diff --binary --no-ext-diff --no-textconv "--output=$temp/lab.patch" $base $layer -- . ':!.github' ':!*.md'
        $apply = @('apply','--no-index',"--directory=$relative/scratch/src")
        git @apply --check "$temp/lab.patch"
        git @apply "$temp/lab.patch"
        $properties = @('-p:OpenCfDriveCustom=true','-p:UpdateRepository=example/ignored')
        dotnet build "$src/OpenCfDrive.slnx" @properties 2>&1 | Tee-Object "$run/build.log"
        dotnet test "$src/tests/CustomIdentity/CustomIdentity.csproj" @properties --logger trx --results-directory $run 2>&1 |
            Tee-Object "$run/identity.log"
    } finally {
        if (!$KeepBuild) {
            $target = Get-Item -LiteralPath $temp -Force
            if ($target.FullName -ne [IO.Path]::GetFullPath("$repo/$relative/scratch") -or
                $target.Parent.FullName -ne [IO.Path]::GetFullPath($run) -or
                ($target.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                ($target.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                ($target.Parent.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Unexpected scratch path. Cleanup refused.'
            }
            Remove-Item -LiteralPath $target.FullName -Recurse -Force
        }
    }
} finally {
    Pop-Location
}
