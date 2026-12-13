# Baseline and isolated tests

[Roadmap](../../ROADMAP.md) · [Design](design.md) · [Upstream testing](../testing.md)

## Upstream v0.7.0

The initial checkout and both default branches matched [8696d3c](https://github.com/dkgs2000/OpenCfDrive/commit/8696d3c12e0a9ff1d53ea3c42687dd598e868217), the [v0.7.0 release](https://github.com/dkgs2000/OpenCfDrive/releases/tag/v0.7.0). Recent changes covered per-item placeholder creation and cleanup, read-only files, themes, sharing during conversion, timestamp queries and slow listings.

All five projects target `net10.0-windows10.0.19041.0`. Use the .NET 10 SDK on Windows, PowerShell, Git and a trusted rclone build. Restore the project dependencies and local tools including dotnet-coverage. The two WiX projects outside the solution restore WiX and Bal from NuGet. A full IDE, global WiX, standalone NuGet CLI and Go are unnecessary for the standard build. Apache and WSL OpenSSH are required only for their CI scenarios.

| Check | Observed result |
| --- | --- |
| Restore and Debug build | Five projects, zero errors or warnings |
| Unfiltered unit and contract suite | 575 passed, 2 failed, 0 skipped. First coverage report 73.83% lines and 61.08% branches |
| Repeat through the wrapper | Same counts and failures |
| Mock WebDAV and Mock S3 | Each passed 27 cases with 47 Cloud-only skips under upstream rules. Engine, database location and server cleanup checks passed |
| WiX | MSI and bootstrapper built for x64 and arm64 at test version 0.0.1. No update source, installation, execution, tag or release |

Both [layout failures](../../OpenCfDrive.Tests/MainFormLayoutTests.cs) concern the [Not synced card](../../OpenCfDrive.App/MainForm.Status.cs) with large text in light mode. The `own rclone` and `rclone stopped` test cases overflow by 26 pixels at 144 DPI in the smallest layout. Isolate font, scaling, theme and window size in a separate fix. Keep both failures visible.

Mock runs used the complete applicable scenario set. They do not exercise Cloud semantics. Contract tests use disposable CFAPI roots. Full Cloud and installer tests require isolated Windows runners. Upstream's [Test](https://github.com/dkgs2000/OpenCfDrive/actions/runs/48990565473) passed all 17 jobs and its [Release](https://github.com/dkgs2000/OpenCfDrive/actions/runs/48999132844) succeeded. Verify fork runs separately.

## Reproduction

Require a trusted disposable local temp path outside all sync roots, suitable for CFAPI and free of spaces. Check the rclone executable resolution order, including the repository and parent directory. Run one suite at a time in a fresh process and inspect each exit status.

```powershell
$env:DOTNET_CLI_HOME = Join-Path $PWD 'artifacts\cli'
$env:NUGET_PACKAGES = Join-Path $PWD 'artifacts\packages'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
dotnet restore OpenCfDrive.slnx --source https://api.nuget.org/v3/index.json
dotnet tool restore
dotnet build OpenCfDrive.slnx --no-restore
pwsh -NoProfile -File .\scripts\custom\Test-Baseline.ps1 -Suite unit
pwsh -NoProfile -File .\scripts\custom\Test-Baseline.ps1 -Suite webdav
pwsh -NoProfile -File .\scripts\custom\Test-Baseline.ps1 -Suite s3
```

The [wrapper](../../scripts/custom/Test-Baseline.ps1) rebuilds and separates TRX results by run. It rejected inherited drive variables and a request for the remote suite. Investigate guard failures without modifying production settings.

For packaging only, select a fresh output directory. The default build script recursively clears its output, which otherwise defaults to the entire artifacts directory.

```powershell
$out = Join-Path $PWD ("artifacts\wix-" + [guid]::NewGuid().ToString("N"))
if (Test-Path -LiteralPath $out) { throw "Output exists" }
.\installer\Build-Installer.ps1 -Version 0.0.1 -Architecture x64,arm64 -OutputDir $out
```

## Isolation limits

- Reject inherited drive and rclone variables. Use fresh temporary paths, an empty configuration and separate cache. Keep fixtures and logs private.
- The unit assembly runs LeftoverTestDrives for matching roots under the current temporary path. Contract tests use random child directories and loopback services. The unauthenticated test RC requires a trusted isolated host and must never be reused for a deployed service.
- Mock uses the upstream harness with disposable directories, temporary servers and per-run credentials. It clears the requested paths and state and may terminate matching processes. The wrapper checks for pre-existing state, conflicts and concurrent wrapper runs. Raw scripts bypass the mutex.
- SyncStatePaths uses the first 16 hexadecimal characters of the normalized root's SHA-256. The service mutex and pipe vary by root, the app instance by settings path, and Shell registration by provider, user and root. Default mock and production builds share a state parent. Never clear that directory. Preserve only isolated test evidence.
- These guards do not provide OS-level isolation. Run real integration and installer checks on disposable Windows instances.


## Post-run checks

A test directory disappeared while its Explorer registration remained. The registration was removed only after matching the full test path, user and root digest. [SyncRootRegistrar](../../OpenCfDrive.Core/CloudFiles/SyncRootRegistrar.cs) documents this risk. A new temporary directory on each run leaves earlier registrations outside the next startup cleanup.

Check processes and Shell registrations against the exact run identifier. Never remove registrations by provider name alone. Stop on ambiguous ownership. Compare unexpected failures with an unchanged baseline and report any additional skips.
