# Native desktop experiment

## Evidence boundaries

The owner checked all 41 files of the earlier 4ac3103 wizard on Windows. Three local and three synthetic remote files matched, with 65,543 reusable bytes. All three passed rehearsal. The 4,096-byte synthetic window at offset 123 succeeded and sync remained blocked. No conversion occurred on the owner's desktop. Hosted CFAPI tests are separate. The owner also verified the 44 files of 6dbad62, exercised the desktop, tray, history and synthetic worker and observed no remaining lab process after exit. The later owner-run empty-object diagnostic identified a missing path with five other fields matching. Keep that distinct from the earlier failed strict check and from any whole-directory guarantee.

## Running the lab

Build a reviewed commit with `scripts/custom/Test-LabOverlay.ps1 -NativeDesktop` in PowerShell 7.4 or later. The script runs the original overlay checks, publishes a separate desktop folder and emits a sibling SHA256SUMS. Automate the comparison of all entries and reject extra files before running. Keep binaries and history outside synced folders. Never install this folder or replace files in an existing installation. Use the unique OpenCfDriveNativeLab executable without arguments for interactive checks. No service installation, shell registration, external endpoint, credential input, rclone configuration or startup migration.

The build selects NativeDesktop as its entry point. The tray window starts an independent child process on demand with inherited standard streams and a small fixed command vocabulary. The lab links the service project as a library, omits its ordinary Program entry and uses the SyncWorker BackgroundService lifecycle. Its ExecuteAsync selects the isolated command session at compile time, without loading ordinary settings, registering the control pipe or starting a daemon. The normal service build selects only its original drive path. Stop closes the input pipe and drains SyncScheduler. The worker verifies its fixed catalog on a timer. Settings can scan three generated files, approve a rehearsal, verify a 4 KiB range and exercise a separate temporary object set. The local journal and history remain in the dedicated OpenCfDrive.Native.Synthetic.18 application data directory. Stop and restart do not restore rehearsal consent. Keep uncertain guard records. Never reset the journal to bypass a hold.

### Continuous folder exercise

New builds use a fresh version 18 application directory. They never import the prior journal. Scan the fixed sample, review the plan and explicitly approve this session. LabLocal and LabRemote are ordinary local folders. Each can change the other. Use only generated test files. Watcher events request a debounced scan. Polling covers missed notifications. No event authorizes a deletion. Recheck identities and hashes before committing. Store displaced files in LabVault, reject links and remove only empty directories. An uncertain dispatch holds the drive. Resume cannot clear that hold.

Both sides allow 2,048 entries, 128 MiB per file, 256 MiB total and depth 24. The vault has a separate limit of 4,096 entries and 512 MiB including staging. No automatic eviction. Matching files establish a baseline without a copy. Concurrent edits are held apart. File identity can correlate moves. A directory move may require multiple individual transfers. The desktop deliberately refuses placeholders in these folders.

The hosted test separately injects an omitted remote member before handoff and schedules two committed-only verification passes. It checks resident identities and unchanged activity, conversion and transfer counts. These checks cannot start unrestricted sync. The nonempty guard, root ownership, generation, plan seal, pending work, scope, membership and resident hashes remain mandatory. Missing live completeness and version evidence still block admission. A shared synthetic placeholder scheduler and a durable native activation path remain integration work.

### Durable synthetic transfers

After review, queue one generated local edit. The worker creates a new ordinary file in Samples, verifies its bytes and binds the volume, directory and file identity to the queue. The Config slot and queued activity commit together in the isolated SQLite store. A second edit cannot replace a pending one. A user pause survives restart and cannot clear a guard hold. After restart, review the sample again before dispatch.

Sync pair verifies the generated content, then sends independently reconstructed test bytes to a new local peer copy. It never sends arbitrary file contents. A subsequent incoming request copies the full original from the in-process native range endpoint to another new file. This separate transfer is counted independently of adoption. The upload receipt atomically advances the queue to incoming, and the verified download completes it. All copies remain. A lost response leaves an unresolved guard and prevents replay. Edited, replaced, unsafe, overlapping or unexpected entries require review. The bounded flat directory allows at most 64 complete pairs. There is no automatic pruning or external destination. Do not use this folder for personal data. This is an explicit two-way sample exchange, without unattended discovery or remote writes.

The closed sample uses in-process HTTP messages. Native TLS contract tests use an independent loopback server. The scratch writer consumes only its own plan, hashes streams and checks observations. It exercises creation, replacement, rename, removal and empty directory predicates in memory. No network mutations, generic payloads or ordinary sync. These records describe simulated operations. No independent security boundary exists between processes of the same user. A future broker must reconstruct a signed request, reject all other paths and methods, check the body, nonce and dual budget before sending, and independently settle the result. Retain the existing Go reservations and tests. Neither a local scratch permit nor a read session can authorize real mutation. Loss of both monotonic witnesses, server condition semantics and account-wide retention pressure remain blockers.

## Disposable Windows checks

Only the separately compiled HostedNative target includes HostedCycle and the shared HostedVerifier. It requires a hosted runner and a fresh generated root. The workflow checks the process and configuration boundary before installing rclone. It opens the form, exercises its worker protocol, reopens the worker, checks history and verifies that prior consent has expired. It exercises two independent CFAPI fixtures.

- The protected scope allows exactly one predetermined synthetic object. Require observed parent membership, repeated independent object checks, the fixture digest, time, local identity and a sealed selection. Record the observation gap and exclusions. Reject handoff and activation. Other objects remain ordinary files. The default build refuses construction of this selection. No reported reusable capacity is added for an incomplete scope.
- The complete fixture has an independent expected set. Interrupt after one item, reopen the journal, resume and check resident identity, hashes and zero transferred bytes before handoff. Check the two pin attribute transitions independently from an explicit release, check allocation, and read through the native callback. Retain the disposable data after unregistering only the owned root.
- Queue a generated local-only edit, pause and exit the worker. The new process must preserve the only copy, require explicit resume and a new review, then record one confirmed upload and keep the local bytes.

The hosted verifier and conversion command are absent from the desktop package. The installed compatibility client still exercises the existing service, queue and removal scenarios. A full installed native lifecycle with editable files, external backend mutations, separately enforced broker privileges and verified uninstall remains open. See [activity evidence](activity.md) and [bounded native sessions](native-range.md).

## Regression notes

The joint baseline initially failed SFTP setup in S04. The unchanged job passed on a single rerun. On `c2201c0`, the concurrent status test returned 14 nulls among 20 requests. In an isolated four-worker process, starting the listener just after a burst left no workers available for the listener or timeout callbacks. Serializing only status connection attempts per pipe let all 20 complete under the same injection. This identifies a reproducible starvation mechanism, but the original runner had no scheduling trace. Keep the original timeout and assertions, and check cancellation and a second independent pipe.

The first hosted run on 30e037d caught a transfer state compatibility regression when the server refused verification after receiving an upload. Preserve the original completion assertion for transport and check the independent pending verification in history and in the tray after reopen. Cloud SFTP S18 also failed. The initial unseen folder request timed out offline. The service reported connectivity restored, but the recorder saw no second listing for that folder before the existing deadline. This does not identify the cause or establish that a later pass resolves it. Keep the original request and time budgets.
# Resident continuation

The portable synthetic desktop uses a fresh .19 workspace. The shared core owns
the two-folder reconciler. Only the hosted build requests a resident continuation
after a complete synthetic handoff. The local side remains the adopted CFAPI
root. The synthetic peer starts with the same bytes as the immutable catalog.
The experiment retires the read connection before editing that generation.
Rebinding callbacks to subsequent mutable versions remains open. The ordinary
desktop cannot register a root or use the separate scoped recall build.

Keep the original activation seal, root handles and queue receipts. Preserve
unresolved activity and version evidence independently of any future display
retention setting. Recovery needs before and after identity, path lineage,
content references and explicit coverage gaps, including external changes.
History alone does not prove recoverability.

### Temporary native desktop

The explicit CFAPI lab build owns one fresh synthetic pair per session. Approval
registers only the new local side. Review and adopt the three resident samples
before starting background reconciliation. The lab can recall the original
sample and review a bounded change to its peer. Rebinding cancels and drains
the old callbacks, checks the resident version, retains the old data and
requires a fresh content source. A requested worker restart passes a
user-protected ticket over inherited streams. It must match the registration,
directory identity, journal generation and admission evidence.

This is a controlled recall window. Do not use Explorer to dehydrate unrelated
files. Partial content, an unresolved update or a queued mutation can prevent
cleanup. Preserve the workspace for review on refusal. A clean exit checks
content around unregistration and keeps the files. There is no unattended
recovery after losing the ticket or proof of a server-side immutable version.
The test MSI is restricted to disposable hosted runners.

Windows can skip files during unregistration. In the lab a length-changing
edit survived byte-for-byte but retained a cloud reparse tag. Before teardown,
check the file ID, cloud identity, full residency and digest. Retain a separate
copy for changed lengths or out-of-sync state, refresh the observed size on
the locked handle without marking anything in sync, and explicitly revert
each placeholder. Verify ordinary file identity and bytes before and after
unregistration. Preserve the workspace on any failure. This does not settle
an upload or authorize similar actions in an existing library.

## Selected workspace

In the synthetic desktop, approve the exact matching files before starting.
Unselected paths stay outside reconciliation. A verified peer revision keeps
the prior and incoming contents under the retention limit, records intent,
drains readers, and updates the clean placeholder. The journal checks both
identities again before publishing the new binding. A pin, edit, missing
preimage or unresolved receipt prevents replacement. Read the latest version
before detaching. Closing retains the registration for a later reconnect.

After activation, **New files** asks for separate approval to create a fresh
Exchange folder on each side. Use only newly generated synthetic data there.
This additional scope uses ordinary files, the same queue and the same
scheduler. It does not convert existing exclusions, authorize deletion or
provide online-only arrivals. A witnessed move within the area can reuse
bytes. A missing source without such evidence requires review. Preserve the
entire pair after any interruption. Reopen the original receipt rather than
starting a new adoption. The local directory identity checks are accident
protection, not isolation from a malicious user who can edit the journal.
