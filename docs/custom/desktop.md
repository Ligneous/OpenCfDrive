# Native desktop experiment

## Evidence boundaries

The owner checked all 41 files of the earlier 4ac3103 wizard on Windows. Three local and three synthetic remote files matched, with 65,543 reusable bytes. All three passed rehearsal. The 4,096-byte synthetic window at offset 123 succeeded and sync remained blocked. No conversion occurred on the owner's desktop. Hosted CFAPI tests are separate. The live 7ae6402 metadata check stopped on the empty object after HTTP 200. The cause is unknown. Keep independent object evidence strict and never infer completeness from two matching observations.

## Running the lab

Build a reviewed commit with `scripts/custom/Test-LabOverlay.ps1 -NativeDesktop` in PowerShell 7.4 or later. The script runs the original overlay checks, publishes a separate desktop folder and emits a sibling SHA256SUMS. Compare all entries and reject extra files. Keep binaries and history outside synced folders. Never install this folder or replace files in an existing installation. Use the unique OpenCfDriveNativeLab executable without arguments only after local approval. No service installation, shell registration, external endpoint, credential input, rclone configuration or startup migration.

The build selects NativeDesktop as its entry point. The tray window starts an independent child process on demand with inherited standard streams and a small fixed command vocabulary. Stop closes the input pipe and drains SyncScheduler. The worker verifies its fixed catalog on a timer. Settings can scan three generated files, approve a rehearsal, verify a 4 KiB range and exercise a separate temporary object set. The local journal and history remain in the dedicated OpenCfDrive.Native.Synthetic.16 application data directory. Stop and restart do not restore rehearsal consent. Keep uncertain guard records. Never reset the journal to bypass a hold.

The closed sample uses in-process HTTP messages. Native TLS contract tests use an independent loopback server. The scratch writer consumes only its own plan, hashes streams and checks observations. It exercises creation, replacement, rename, removal and empty directory predicates in memory. No network mutations, generic payloads or ordinary sync. These records describe simulated operations. No independent security boundary exists between processes of the same user. A future broker must reconstruct a signed request, reject all other paths and methods, check the body, nonce and dual budget before sending, and independently settle the result. Retain the existing Go reservations and tests. Neither a local scratch permit nor a read session can authorize real mutation. Loss of both monotonic witnesses, server condition semantics and account-wide retention pressure remain blockers.

## Disposable Windows checks

Only the separately compiled HostedNative target includes HostedCycle and the shared HostedVerifier. It requires a hosted runner and a fresh generated root. The workflow checks the process and configuration boundary before installing rclone. It opens the form, exercises its worker protocol, reopens the worker, checks history and verifies that prior consent has expired. It exercises two independent CFAPI fixtures.

- The protected scope allows exactly one predetermined synthetic object. Require observed parent membership, repeated independent object checks, the fixture digest, time, local identity and a sealed selection. Record the observation gap and exclusions. Reject handoff and activation. Other objects remain ordinary files. The default build refuses construction of this selection. No reported reusable capacity is added for an incomplete scope.
- The complete fixture has an independent expected set. Interrupt after one item, reopen the journal, resume and check resident identity, hashes and zero transferred bytes before handoff. Exercise one explicit release, check allocation, and read through the native callback. Retain the disposable data after unregistering only the owned root.

Neither command is available in the desktop package. The lab worker does not replace the production SyncWorker or start ordinary sync. The installed compatibility client still exercises the existing service, queue and removal scenarios. A full installed native lifecycle with editable files, pin transitions, network mutation, separately enforced broker privileges and verified uninstall remains open. See [activity evidence](activity.md) and [bounded native sessions](native-range.md).

## Regression notes

The first hosted run on 30e037d caught a transfer state compatibility regression when the server refused verification after receiving an upload. Preserve the original completion assertion for transport and check the independent pending verification in history and in the tray after reopen. Cloud SFTP S18 also failed. The initial unseen folder request timed out offline. The service reported connectivity restored, but the recorder saw no second listing for that folder before the existing deadline. This does not identify the cause or establish that a later pass resolves it. Keep the original request and time budgets.
