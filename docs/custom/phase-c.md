# Full-client isolation

Only synthetic testing is enabled. The installer workflow runs on disposable hosted Windows. It has internet access and exercises no personal account. Neither its runner checks nor a custom endpoint can enforce egress restrictions.

## Evidence to collect

| Test | Scope of the assertion |
| --- | --- |
| Hosted installer lifecycle | Fresh x64 install, actual background tray, managed rclone with a local alias, registered and connected service in the expected scope. Enumerate a placeholder and read the synthetic bytes. Check the service fetch count, restart and confirm zero additional content fetched. |
| Uninstall in the same job | Inside the registered root, retain the fully downloaded file and the only copy of a separate local file added **after** stopping both processes. Check both hashes before and after uninstall, conversion of the resident file to a normal file, and the final contents of the alias directory. This checks final state only. The local-only file never entered the upload queue. |
| Hosted adoption contracts in `tests/Adoption/BatchContracts.cs` | Existing files, interrupted conversion, reviewed handoff, watcher, scheduler, fetch, pin and release. The isolated target remains separate from the installed tray. |
| Cloud and mock E2E, shell and recovery contracts | Local edits, server changes, moves, offline transitions, shell state, process interruption and durable pending work. Check the individual results, especially E2E S01–S18, C24–C25, `ItemStateContractTest` and `SyncRecoveryTests`. |

No test here establishes visual Explorer or tray rendering, recovery across an OS reboot, production batch review policy, retention of online-only content on uninstall, or a live provider connection through a broker.

## Offline media

PowerShell 7.2+ on Windows. Use a private, trusted checkout on an ordinary local volume with no sync or concurrent writers. Check the installer and rclone pins against independently reviewed build records. The script accepts two binaries with no alternate streams. Stop on unexpected metadata, never remove a security marker to pass the check.

```powershell
./scripts/custom/Test-PhaseCMedia.ps1
. ./scripts/custom/PhaseC-Media.ps1
$folder = New-PhaseCMedia -Setup $installer -SetupSha256 $installerPin -Rclone $rclone -RcloneSha256 $rclonePin
Assert-PhaseCMedia $folder $installerPin $rclonePin
```

The script copies only the two pinned payloads and generates a private **inert** Windows Sandbox template under ignored `artifacts/`. It never starts a guest or runs those binaries. The template contains a local path. Never publish it. The test uses dummy bytes, edits its own disposable template and payload and verifies rejection. Never deploy a test output. Before any separately approved launch, verify the real package again and secure it against later changes. A writable host or another writer can change a mapping after verification.

## Choice of environment

| Option | Isolation, compatibility and cost |
| --- | --- |
| [Windows Sandbox](https://learn.microsoft.com/en-us/windows/security/application-security/application-isolation/windows-sandbox/windows-sandbox-configure-using-wsb-file) | Short desktop smoke tests. Explicitly disable networking, clipboard, camera, microphone, vGPU and printers. Enable Protected Client. Only the two-file payload directory is mapped read-only. CFAPI and shell integration need a guest probe. Discarding the session loses state. |
| Dedicated Hyper-V Windows guest | Preferred for persistent NTFS, CFAPI, Explorer, tray and cold restart. Higher setup cost. Use a separate disk, basic session, fresh local account, zero virtual NICs, no drive, device or clipboard redirection, shared credentials or writable host mappings. Import reviewed bits by read-only media, detach before testing. |
| Separate low-privilege user and external network controls | Lower startup cost, shared host kernel and possible shared path and process access. Requires independent policy for every process and protocol plus filesystem isolation. Inadequate evidence for personal account testing. |
| Dedicated offline hardware | Strong physical separation with no NICs or host shares. Highest operational cost. Useful if guest CFAPI or UI differs from the target. |

## Remaining gates

1. Get separate approval for guest provisioning, host feature changes or launching a Sandbox. No script here performs them. Verify guest CFAPI registration on a new disposable root, physical isolation of data, zero adapters and no host resources from outside the client. Probe with synthetic canaries. Do not trust guest claims alone. Test UI, shell, restart, queued work and retention before discarding the guest.
2. A future [Hyper-V socket](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/make-integration-service) could connect a guest shim to a dedicated host broker without an IP network. Host registration requires separate approval. Restrict peer VM and service identity, audit other host integration services and close alternate channels. [PowerShell Direct](https://learn.microsoft.com/en-us/windows-server/virtualization/hyper-v/powershell-direct) is for separately approved provisioning only.
3. Only the broker may hold a provider credential. Require exact account, mount, operation, source and destination components, body, version and durable budgets. No arbitrary URL or generic tunnel. Client and rclone get only synthetic credentials. Exercise broker loss, stale sessions and credential rejection against a fake server. Verify no alternate route, no mutation retry or queue acknowledgement and durable pause through a restart before permitting any real workload. The read-only projection and offline ledger alone cannot provide these guarantees.
