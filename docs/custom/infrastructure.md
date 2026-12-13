# Custom build and verification

The Custom branch builds on the [initialization PR](https://github.com/Ligneous/OpenCfDrive/pull/1). It retains the upstream projects, namespaces and sync semantics. Default builds still carry the upstream identity. Keep both builds off production desktops until coexistence is verified.

## Git connectivity

Git supports repository-scoped proxy configuration. Configure it locally as needed. Keep TLS certificate verification enabled. Standard fetch, fast-forward pull and push have been verified.

## Isolation boundaries

| Area | Implemented | Remaining checks |
| --- | --- | --- |
| Build | [Build properties](../../Directory.Build.props) separate intermediate files and outputs. [ProductIdentity](../../OpenCfDrive.Core/ProductIdentity.cs) selects product, executable and registration names and GUIDs at compile time | Some upstream UI text and artwork remain |
| Installer | [WiX identity](../../installer/Identity.wxi) separates MSI and Bundle upgrade codes, fixed components, Programs directories, shortcuts, registry, startup and notifications | Dual install, upgrade, rollback, uninstall order and path overrides |
| Storage | [CustomLab](../../OpenCfDrive.Core/Configuration/CustomLab.cs) restricts the drive and synthetic server to separate children of the Custom application data directory. Settings, state, logs, cache, downloads, mutexes and pipes use separate identities | Stale directories, access failures, aliases and concurrent path changes |
| Cloud Files | Separate provider, context and Shell identifiers. Check overlap, redirection, driver registration and WinRT ownership. Reject driver-only fallback and recheck before unregistering | Failed queries, stale registration, restart and reinstall. Refuse unowned existing drives, even empty ones. Preserve data on removal |
| Processes | Separate executable and service control identities. Custom MockService refuses startup. CLI and managed rcd clear inherited rclone variables and use in-memory configuration with a synthetic lab alias. External RC is disabled. Preserve managed authentication, dynamic loopback allocation and Job Object cleanup | Validate lifecycle and alias behavior in a disposable VM. Default Mock results do not establish Custom behavior |
| Updates | No automatic startup by default. Custom rejects installer repository arguments and omits the update feed. Test versions are for packaging only | Default Release still builds upstream identity. Design a separate feed, asset names, version sequence and signing before distribution |

The lab requires explicit saved configuration before synchronization. Never put personal files in the lab. These controls assume a trusted local user, filesystem and executable. They cannot contain a malicious local process or a concurrent link swap.

## Reproduction

Use the [baseline](baseline.md) SDK settings and safety checks. Both output paths must be new. Default packaging clears its output directory. Keep the upstream suite on the default identity and run the Custom tests separately.

```powershell
dotnet build OpenCfDrive.slnx
pwsh -NoProfile -File .\scripts\custom\Test-Baseline.ps1 -Suite unit
dotnet build OpenCfDrive.slnx -p:OpenCfDriveCustom=true
dotnet test tests/CustomIdentity/CustomIdentity.csproj -p:OpenCfDriveCustom=true -p:UpdateRepository=example/ignored
$base = Join-Path $PWD ("artifacts\package-" + [guid]::NewGuid().ToString("N"))
if (Test-Path -LiteralPath $base) { throw "Output exists" }
.\installer\Build-Installer.ps1 -Version 0.0.1 -Architecture x64,arm64 -OutputDir "$base\default"
.\installer\Build-Installer.ps1 -Custom -Version 0.0.2 -Architecture x64,arm64 -OutputDir "$base\custom"
foreach ($arch in 'x64','arm64') {
    .\scripts\custom\Test-PackageIdentity.ps1 -DefaultMsi "$base\default\OpenCfDrive-0.0.1-$arch.msi" -CustomMsi "$base\custom\OpenCfDriveCustom-0.0.2-$arch.msi"
}
```

## Recorded results

Both solutions built with no warnings or errors. All 17 Custom identity cases passed, including environment overrides, external RC, startup, overlap, registration and forced update metadata. The memory-only alias was checked with synthetic data. Default x64 and both Custom architectures built MSI and EXE packages. Read-only MSI comparisons passed against both baseline architectures and a rebuilt default x64 package. Passing two default MSIs was correctly rejected. No installer ran.

The unchanged default suite ran twice with 577 cases and zero skips. The first run reported 574 passes and three failures. The second reported 573 passes and four failures.

- Both runs reproduced the two baseline layout failures.
- The theme round-trip test failed once per run, with different starting themes. Settings showed a radio-button count mismatch. Targeted comparisons reproduced the issue in four of four upstream cases and three of four branch cases. The cause is open.
- One RC client test failed while starting its disposable HTTP listener before the client request. Both revisions passed all 19 cases in focused reruns. The intermittent failure remains unexplained.

No matching registrations or test processes remained after the two runs. No Custom client or service was launched. Full Cloud and installation results require separate evidence.

## CI and coexistence

The [Test workflow](../../.github/workflows/test.yml) uses read-only contents access. A feature-branch push alone does not trigger it. Check workflow discovery independently of repository permissions and file presence. Once registered, use Test on a reviewed branch. Never dispatch Release for diagnostics.

The branch adds a Custom identity and offline package comparison job to the 17 upstream jobs. The 13 E2E jobs and x64 install and removal still exercise the default product. Record run URLs and job conclusions without copying raw logs.

Use a clean disposable VM with synthetic data. Snapshot default registration, processes, settings and file digests. Install Custom and verify independent icons, pipes, roots and rclone instances. Test overlapping paths, junctions, injected settings, cross-process shutdown, restart and ownership. Upgrade Custom and remove each product first in separate trials. Compare the other installation and data with the snapshot. Verify interrupted setup, leftover registrations and preservation of unsynced data before declaring coexistence safe.
