# Product development and isolated builds

## Routine changes

1. Fetch origin and upstream, check the worktree, fast-forward main from origin and create a focused `feature/<topic>` branch. Keep unrelated edits and lab identity out. Commit reviewed paths with the approved public identity and UTC author and committer dates.
2. Build the product and run the [isolated baseline](baseline.md) and targeted fixtures. Use separate wrapper processes in sequence. Review changes to the upstream cleanup script before running mocks. Do not run raw startup, unregister or remote harness commands on a shared machine.
3. For optional lab builds on Windows, use PowerShell 7.4 or newer with the baseline SDK settings and a clean checkout. Fetch the lab reference if the clone lacks the pinned objects. Run `pwsh -NoProfile -File .\scripts\custom\Test-LabOverlay.ps1`. It uses HEAD by default. Supply `-Revision <reviewed-commit>` to test another product snapshot. Build only trusted commits.
4. Review the product diff independently of the lab. Push the feature only to origin and open a draft PR against the fork's main. Test runs on PR changes, main pushes and manual dispatch. Inspect unit, contract, Cloud, Mock, package, install and coverage jobs. Confirm the checked head and base before requesting merge approval. The [initial PR](https://github.com/Ligneous/OpenCfDrive/actions/runs/49129402439) passed 17 jobs.
5. Return product fixes to the feature branch. Lab corrections belong on the isolated reference line. Propose any generally applicable production safeguard separately with regression tests.

## Why a temporary patch

The lab reference is `codex/feature-custom-isolation`. The tool derives a patch from the reviewed initialization tip through the packaging commit, excluding documentation and workflows. It exports tracked product sources to a fresh ignored directory and checks the patch there before applying it. No branch switching, staging, auto-resolution or three-way fallback occurs. Missing objects, conflicts or failed checks stop the run. Review upstream semantic drift even after a clean application.

The tool builds the combined solution and runs CustomIdentity only. Logs and TRX remain private under artifacts. Scratch files are removed by default. `-KeepBuild` retains the isolated source and binaries for inspection. Never release this output. The tool does not run the GUI, service or installer.

| Concern | Product and baseline | Lab only |
| --- | --- | --- |
| Storage and IPC | Upstream settings overrides, temporary roots, state per root, mutexes and pipes. Some parent directories and identifiers remain shared | Separate data, logs, caches, startup, notifications, mutexes and pipes |
| Windows identity | Default EXE, CFAPI and installer identities | Distinct process names, provider and Shell identifiers, MSI and Bundle upgrade codes, components, paths and uninstall targets. Environment variables alone cannot change these |
| Backend | MockService, disposable WebDAV, S3 and SFTP servers, temporary rclone, existing job and RC management | Fixed local alias, in-memory configuration, inherited rclone variable filtering, no external RC, disabled updates |
| Verification | Product Debug and Release, unmodified upstream Test matrix | Build flag, lab identity tests and offline MSI table comparison. Repeat both architectures after changing packaging |

Root ownership checks, overlap rejection and exact process targeting merit separate product review. Fixed lab paths, rejection of existing roots and disabling fallback are too restrictive as general product policy. The upstream mock harness already supplies disposable backends. Do not duplicate them in the client.

Before local interactive use, validate both installations in a disposable Windows VM with synthetic sentinels. Verify simultaneous operation, registration, shutdown, restarts, rejected overlaps and links, upgrades, interruption and both removal orders. Confirm the other installation remains unchanged. An identity change cannot provide OS isolation.

## Integration and release

Use an `integration/<version>` branch from main. Compare upstream commits and features, retire superseded work after testing and inspect semantic conflicts in sync, SQLite, CFAPI, migration, safety controls and encoding. Merge upstream only there. Run full product regression, then test the overlay separately. Adapt the lab on its own branch and update the reviewed pin only after verification. Require approval before integration.

Release only an accepted main revision with separate approval. Retain the upstream installer and updater pipeline. Check the repository passed through `Build-Installer.ps1 -Repository`, signing, versions, release notes, asset names, hashes and absence of lab or private material. Test switching from the upstream client, pending updates, database and settings retention, upgrade and rollback in disposable Windows environments. Never dispatch Release or push version tags for diagnostics.
