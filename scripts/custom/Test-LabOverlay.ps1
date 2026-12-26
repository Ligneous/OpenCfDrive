#requires -Version 7.4
# Build and test a committed snapshot only. Never launch or install a client.
[CmdletBinding()]
param(
    [string]$Revision = 'HEAD',
    [switch]$KeepBuild,
    [switch]$NativeDesktop,
    [switch]$CfLab,
    [switch]$LiveLab,
    [switch]$LibraryLab,
    [switch]$ReadOnlyVisit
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
        # Re-anchor only the three unchanged lines after the pinned lab guard.
        # Unknown startup layouts must fail before any build.
        $engine = Join-Path $src 'OpenCfDrive.Core/CloudFiles/CloudSyncEngine.cs'
        $source = [IO.File]::ReadAllText($engine).Replace("`r`n", "`n")
        $entry = "    public async Task<SyncRootStatus> InitializeAsync(CancellationToken cancellationToken = default)`n    {`n"
        $original = @(
            '        Directory.CreateDirectory(_syncRootPath);'
            '        _store.Initialize();'
            '        _transfers = new TransferLog(_store.GetTransfers(), KeepTransfer, removed: RemoveTransfer);'
        )
        $guarded = @(
            '        if (!_store.StillCurrent(ExpectedGeneration)) throw new SyncHeldException();'
            '        var missingRoot = !KnownPath(_syncRootPath, directory: true);'
            '        _store.Initialize();'
        )
        $handoff = @(
            $guarded[0]
            '        await AdmitAsync(cancellationToken).ConfigureAwait(false);'
            $guarded[1]
        )
        if ($source.Contains($entry + (($handoff + $guarded[2]) -join "`n") + "`n")) {
            $guarded = $handoff
        } elseif ($source.Contains($entry + ($handoff -join "`n") + "`n")) {
            throw 'Unexpected initialization after admission.'
        }
        if ($source.Contains($entry + ($guarded -join "`n") + "`n")) {
            $patch = [IO.File]::ReadAllText("$temp/lab.patch")
            $old = ' ' + ($original -join "`n ") + "`n"
            $new = ' ' + ($guarded -join "`n ") + "`n"
            if ($patch.IndexOf($old, [StringComparison]::Ordinal) -lt 0 -or
                $patch.IndexOf($old, [StringComparison]::Ordinal) -ne $patch.LastIndexOf($old, [StringComparison]::Ordinal)) {
                throw 'Unexpected pinned initialization hunk.'
            }
            [IO.File]::WriteAllText("$temp/lab.patch", $patch.Replace($old, $new))
        } elseif (!$source.Contains($entry + ($original -join "`n") + "`n")) {
            throw 'Unreviewed product initialization. Review overlay compatibility.'
        }
        $apply = @('apply','--no-index',"--directory=$relative/scratch/src")
        git @apply --check "$temp/lab.patch"
        git @apply "$temp/lab.patch"
        $patched = [IO.File]::ReadAllText($engine).Replace("`r`n", "`n")
        if (!$patched.Contains($entry + "        if (ProductIdentity.IsCustom)`n")) {
            throw 'Lab validation must precede product initialization.'
        }
        $properties = @('-p:OpenCfDriveCustom=true','-p:UpdateRepository=example/ignored')
        dotnet build "$src/OpenCfDrive.slnx" @properties 2>&1 | Tee-Object "$run/build.log"
        dotnet test "$src/tests/CustomIdentity/CustomIdentity.csproj" @properties --logger trx --results-directory $run 2>&1 |
            Tee-Object "$run/identity.log"
        if ($NativeDesktop -or $CfLab) {
            $exe = if ($CfLab) { 'OpenCfDriveCfLab.exe' } else { 'OpenCfDriveNativeLab.exe' }
            $out = Join-Path $run 'desktop'
            dotnet publish "$src/OpenCfDrive.App/OpenCfDrive.App.csproj" -c Release -o $out `
                -p:OpenCfDriveCustom=true -p:AdoptionLab=true -p:NativeDesktopLab=true -p:HostedNative=false "-p:CfLab=$($CfLab.IsPresent)" "-p:LiveLab=$($LiveLab.IsPresent)" "-p:LibraryLab=$($LibraryLab.IsPresent)" "-p:ReadOnlyVisit=$($ReadOnlyVisit.IsPresent)"
            if (!(Test-Path -LiteralPath "$out/$exe") -or
                @(Get-ChildItem -LiteralPath $out -Recurse -Filter '*.exe').Count -ne 1) {
                throw 'Unexpected desktop identity.'
            }
            Set-Content -LiteralPath "$out/COMMIT" -Value $commit -Encoding ascii
            $files = Get-ChildItem -LiteralPath $out -Recurse -File
            $files | ForEach-Object {
                $name = [IO.Path]::GetRelativePath($out, $_.FullName)
                "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $name"
            } | Set-Content -LiteralPath "$run/SHA256SUMS" -Encoding utf8
            Write-Host "Native desktop package in $relative/desktop"
        }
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
