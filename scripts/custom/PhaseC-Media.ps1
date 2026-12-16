#requires -Version 7.2
# Offline preparation only. No installer, sandbox, VM or network operations.
# Dot-source from a trusted checkout outside sync clients. Treat output as private.

$script:PhaseCRepo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..')).TrimEnd('\')

function Assert-PhaseCPath([string]$Path) {
    if (!$IsWindows -or $Path -cnotmatch '^[A-Za-z]:\\[^:*?"<>|%/\[\]]+$' -or
        [IO.Path]::GetFullPath($Path) -cne $Path -or
        [IO.DriveInfo]::new($Path.Substring(0,3)).DriveType -ne 'Fixed') {
        throw 'Use a canonical local path on a fixed drive.'
    }
    $segment = [IO.Path]::GetPathRoot($Path)
    foreach ($name in $Path.Substring(3).Split('\')) {
        if (!$name -or $name -match '[ .]$') { throw 'Ambiguous path component.' }
        $segment = [IO.Path]::Combine($segment, $name)
        # Reject offline, recall-on-open, recall-on-data-access and reparse points.
        if ([int][IO.File]::GetAttributes($segment) -band 0x441400) {
            throw 'Only ordinary local directories and files are accepted.'
        }
    }
}

function Get-PhaseCTemplate([string]$Payload) {
    $escaped = [Security.SecurityElement]::Escape($Payload)
    return @"
<Configuration>
  <Networking>Disable</Networking>
  <ClipboardRedirection>Disable</ClipboardRedirection>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <PrinterRedirection>Disable</PrinterRedirection>
  <vGPU>Disable</vGPU>
  <ProtectedClient>Enable</ProtectedClient>
  <MappedFolders>
    <MappedFolder>
      <HostFolder>$escaped</HostFolder>
      <SandboxFolder>C:\PhaseCMedia</SandboxFolder>
      <ReadOnly>true</ReadOnly>
    </MappedFolder>
  </MappedFolders>
</Configuration>
"@
}

function Test-PhaseCFile([string]$Path, [string]$Sha256, [string]$CopyTo) {
    Assert-PhaseCPath $Path
    if ($Sha256 -notmatch '\A[a-f0-9]{64}\z') { throw 'Expected a SHA-256 pin.' }
    if (@(Get-Item -LiteralPath $Path -Stream * -ErrorAction Stop).Count -ne 1) { throw 'Unexpected additional streams.' }
    $source = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
    try {
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($source))
        if (!$source.Length -or $hash -ne $Sha256) { throw 'Unexpected binary.' }
        if ($CopyTo) {
            $source.Position = 0
            $target = [IO.File]::Open($CopyTo, 'CreateNew', 'Write', 'None')
            try { $source.CopyTo($target) } finally { $target.Dispose() }
        }
    } finally { $source.Dispose() }
}

function Assert-PhaseCMedia([string]$Folder, [string]$SetupSha256, [string]$RcloneSha256) {
    $payload = [IO.Path]::Combine($Folder, 'payload')
    $template = [IO.Path]::Combine($Folder, 'offline.wsb.template')
    Assert-PhaseCPath $payload
    Assert-PhaseCPath $template
    if (@(Get-Item -LiteralPath $template -Stream * -ErrorAction Stop).Count -ne 1 -or
        [IO.Directory]::GetFileSystemEntries($Folder).Length -ne 2 -or
        [IO.Directory]::GetFileSystemEntries($payload).Length -ne 2 -or
        [IO.FileInfo]::new($template).Length -gt 8192 -or
        ![string]::Equals([IO.File]::ReadAllText($template), (Get-PhaseCTemplate $payload), 'Ordinal')) {
        throw 'Unexpected folder contents or sandbox configuration.'
    }
    Test-PhaseCFile ([IO.Path]::Combine($payload, 'setup.exe')) $SetupSha256
    Test-PhaseCFile ([IO.Path]::Combine($payload, 'rclone.exe')) $RcloneSha256
}

function New-PhaseCMedia([string]$Setup, [string]$SetupSha256, [string]$Rclone, [string]$RcloneSha256) {
    $ErrorActionPreference = 'Stop'
    $repo = $script:PhaseCRepo
    Assert-PhaseCPath $repo
    $out = Join-Path $repo 'artifacts'
    $null = [IO.Directory]::CreateDirectory($out)
    Assert-PhaseCPath $out
    $folder = (New-Item -ItemType Directory -Path (Join-Path $out ('phase-c-' + [guid]::NewGuid().ToString('N')))).FullName
    $payload = (New-Item -ItemType Directory -Path (Join-Path $folder 'payload')).FullName
    Test-PhaseCFile $Setup $SetupSha256 (Join-Path $payload 'setup.exe')
    Test-PhaseCFile $Rclone $RcloneSha256 (Join-Path $payload 'rclone.exe')
    [IO.File]::WriteAllText((Join-Path $folder 'offline.wsb.template'), (Get-PhaseCTemplate $payload))
    Assert-PhaseCMedia $folder $SetupSha256 $RcloneSha256
    return $folder
}
