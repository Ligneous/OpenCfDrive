# Native Koofr and the shared engine

The long-term Koofr path is a .NET backend. Keep rclone for existing configurations and other providers. Change the connection layer incrementally. Never change providers or migrate a root on an error.

## Dependency audit and first seam

- CloudSyncEngine.Start builds the rclone clients, binds identity, starts ServerConnection and registers SyncRootConnection. The probe and CFAPI content path now use RcloneBackend and IRangeSource. Preserve RC/serve behavior, including the older prefix skip if the server ignores Range. The adapter's remote digest identifies configuration only. The existing generation, config and scope guards remain authoritative.
- List and supplemental metadata, Guard, Move, Recovery and upload in CloudSyncEngine still call RcloneRcClient. They depend on RC status semantics, destination probes, job/group tracking, local-copy vs multipart choice, hash/time features and postflight checks. Port each behind explicit capabilities with queue and uncertainty tests before replacing it. RemoteCapabilities currently means rclone features.
- SyncScheduler, ServerConnection callbacks, CloudPlaceholderService, CFAPI transfer, local conflict preservation, SQLite and recovery are shared. SyncWorker, DriveSettings, daemon bootstrap, RcloneDownloader (binary acquisition), Settings and diagnostics still provision or describe rclone. Tray progress can consume the shared transfer events. Ordinary service startup remains legacy. A provider selector must bind a new generation to an independently validated account, mount, root and protocol before allowing a switch.
- ICloudBackend combines the existing inventory contract with health, object metadata, identity, evidence capabilities and byte windows. ICloudWriter is optional. A possibly sent mutation is held independently of the returned error. No native write transport is registered. KoofrConditions describes version predicates only. NativeMutationTests exercises a test-only in-memory writer with cancellation, SHA-256, wrong targets, concurrent changes and lost replies. Only the Go tests exercise a signed reservation plus actual SDK requests against synthetic TLS. Preserve the queue and reserve before sending. No credential or root migration.

## Protocol evidence

Use HttpClient with explicit protocol validation. It fits .NET cancellation, streams and CFAPI without a new runtime or IPC for normal reads. A Go helper can reuse SDK serialization but adds binary distribution and a separate error, progress and cancellation protocol. Keep Go as a contract oracle and for independently scoped experiments. No external implementation was copied.

The [SDK](https://github.com/koofr/go-koofrclient/blob/cbd7fc9ad6a6/client_files.go#L197-L229) and [rclone](https://github.com/rclone/rclone/blob/v1.76.1/backend/koofr/koofr.go) are MIT references. Request shapes do not establish response guarantees. See [application passwords](https://koofr.eu/help/koofr_with_webdav/why-does-my-rclone-connection-not-work/). Treat them as account-wide. Do not assume OAuth registration, PKCE, read-only or folder grants. Phase A established known fixture MD5 observations. B-read established compatibility of a local projection with rclone. Neither verified live FilesInfo or Range. The separate Object-read gate needs complete independent path, name, type, size, MD5 and millisecond time between two matching lists. It cannot rule out ABA.

NativeKoofrBackend accepts a fixed synthetic scope, offline messages or reviewed loopback TLS. It uses a credential callback and validates hosted primary ownership and read permission. No discovery, redirect, proxy, user settings or production selection. Direct metadata and legacy RC projection validation share KoofrInventory. Only the latter requests MappingAsync. Listings remain observations. A batch of up to 128 objects compares independent metadata between two parent lists. The original comparison path spends three requests per operation including identity and mount. Checking N objects in batches therefore costs 3 × (N + 2 × ceil(N / 128)) calls for one directory, with repeated listing bytes. Avoid extrapolating lab latency to a real service.

Full reads verify MD5. Partial ranges require exact 206, bounds, total and length, with pinned metadata before and after. Partial content lacks a cryptographic subrange witness. [Read sessions](native-range.md) bound staged bytes and outstanding readers, including delivered streams. Time to expose bytes includes staging. No silent whole-object fallback. Immutable revisions and independent chunk proofs remain unverified.

## Synthetic workflow

Build the standalone tools/PreflightPreview project on a clean lab desktop. Choose **Koofr Native / Synthetic Lab**, scan and explicitly rehearse. It writes disposable sample files, rechecks the plan and refuses sync. After rehearsal, Read sample range verifies 4 KiB at offset 123 using only the in-memory protocol fixture. No endpoint input, daemon, service or registration. Settings links this same wizard only with AdoptionLab enabled. Test-LabOverlay validates the separate product identity and does not grant installation permission.

Only a closed fixture with an independently generated complete expected set supplies adoption completeness. In the hosted contract, seed a fresh test root, verify all objects, save the approved plan, interrupt after one conversion, reopen SQLite, resume, review handoff and check resident bytes with zero content requests. Then explicitly release one file and read through the real CFAPI callback. The workflow checks before installing rclone, watches for process starts and uses an absent configuration path. The existing rclone matrix follows. The separate hosted installer test checks a waiting upload during two service cycles and its only copy after uninstall. It uses the compatibility backend. See [the desktop experiment](desktop.md) for the separate tray and child worker. A deployed production native lifecycle remains open.

For a general per-object mode persist exact path spelling, parent membership, version, digest, local identity, generation, user intent and outcomes. Keep unresolved entries untouched. Do not infer deletion from omission. Hold writes, background reconciliation and release while an item is outside the verified set. Require independent resolution, fresh scope and ownership checks, a new plan and separate handoff before ordinary sync. No changes to OpenPrimary or verifiedKoofrMetadata.

## Security and later capabilities

A future experimental broker alone should hold credentials. Bind authenticated IPC and restricted ACLs to distinct principals with externally enforced egress and storage isolation. If a desktop cannot enforce this, use a disposable VM. A shared user, loopback or different config cannot enforce the boundary. The broker must reconstruct exact allowed requests, independently validate versions, identity, body and signed permit and record budgets in both ledgers. Unknown responses and broker loss require a durable hold, independent observation and no replay. Both ledgers can still roll back together without an independent monotonic witness. No live writes, conditional atomicity or account retention margin are assumed.

Keep trash listing, paged versions, historical reads and conflict-checked restoration optional. [Trash](https://koofr.eu/help/delete-and-restore-files-and-folders/can-i-restore-my-deleted-files/) has plan-specific windows and [capacity eviction](https://koofr.eu/help/delete-and-restore-files-and-folders/do-deleted-files-take-up-storage-space/). Published trash windows are 7 days free and 30 days paid, subject to eviction at 20% of quota. [Versions](https://koofr.eu/help/create-upload-and-rename-files/how-many-past-versions-of-the-files-are-stored-in-koofr/) cover up to five previous versions, for 120 days free or up to two years paid. Files over 5 GB are excluded. Recheck before planning any restore. [AeroFTP](https://github.com/axpdev-lab/aeroftp/blob/9ad5baa8a0b44662c0a4f5429663e6811734f1dd/src-tauri/src/providers/koofr.rs#L1844-L2058) is GPL research material only. Do not infer API guarantees or complete pagination. Rewind needs verified snapshots, path/identity lineage, recoverable bytes, activity, preview, approval and explicit gaps. Proactive retention remains opt-in. A future versioned, reversible segment map must cover discovery, object access, transfers, moves, adoption and restore, escape its own marker and reject normalization, case and length collisions. Keep existing names unchanged.
## Bounded library

The opt-in LibraryLab variant adds a separately enrolled broker to the temporary Native desktop. The original closed fixture remains available for regression. Credentials and network routing stay out of the worker. One process owns a bounded command and can reuse a TLS connection across identity, scope, listing, mutation and readback. Local admission is limited to a flat, explicitly staged subset. Nested ordinary documents can enter the shared persistent queue after handoff. Full-file verification is limited to small objects. There is no assumption of an immutable remote version.

Each dispatch reserves cumulative capacity and a unique operation identifier. Only a positive receipt and independent metadata and body checks permit confirmation. Matching content alone cannot prove execution. A specifically reviewed create with a receipt but inaccessible content may be permanently excluded. Retain the queue, guard, original, local snapshot and audit trail. Do not infer that the bytes were verified or repeat that request. Unknown members, ambiguous paths and missing entries stop discovery. Neither an omitted member nor a local rename authorizes a delete.

Discovery backs off when idle and reserves the tail of the allowance for explicit checks. The pinned SDK exposes listing and object queries without a verified change cursor. A local projection is not the source of authority. The broker independently enumerates the enrolled subtree and checks prior versions on each mutation. One additional online-only arrival can bind to a separate sealed file identity. Other additions use verified whole-file intake. Updating a currently admitted placeholder still requires independent revision review. Same-user storage does not defend against joint rollback.

## Workspace acceptance

The portable library build reads an adjacent test selection. A relative folder below `pairs` selects the same broker subtree. A fresh temporary working copy is the conversion target. Ancestors, ordinary file IDs, links, case and normalized paths are checked before adoption. The preview covers the intersection approved for this experiment. An unverified or changed selection cannot start. A complete manifest for the registered test tree says nothing about a different library.

Keep one broker per worker. The broker rechecks the grant and journal on each command. It pins the verified request prefix against writes and deletion and checks both journals and subsequent reservations. A new process starts cold. The extension carries forward previous spend and cannot replenish on a rebind. Neither two local files nor a user-scoped secret prevents coordinated rollback by the same user.

Discovered files have individual placeholder identities and independent activity bindings. A callback consumes only a pinned, verified object. The first range may fetch the complete bounded object. No immutable random-access guarantee is assumed. A clean exit may recall outstanding online files to preserve ordinary files before deregistration. After access denial keep the immutable source and unresolved evidence. A positive metadata receipt alone cannot prove readable content.

### Remaining entry conditions

- **Product** — Bind working roots directly to independently owned directories, reconcile exclusions per item, recover interrupted attachment and support safe identity replacement after editor saves.
- **Server** — Establish absence, condition and move semantics with independent destination and source evidence. An incomplete listing cannot authorize a delete. Keep historical content recovery disabled without byte-level evidence.
- **Safety** — Separate credentials and egress across principals and add rollback-resistant state. Preserve uncertain receipts and sole local copies independently of ordinary activity retention.
- **Scale** — Replace per-directory rescans with verified change tracking where supported. Bound memory and request cost of untrusted large trees and validate partial reads against reliable version evidence.
- **Desktop** — Exercise upgrade, sign-out, shell integration, recovery and removal with live pending work in isolation. The compatibility installer and the synthetic MSI do not establish live lifecycle coverage.

## Direct-root alpha

A controlled local choice under the experimental client's Existing directory maps to an enrolled test subtree. The paired inventory remains an independent allowlist. The selected directory itself is registered. Its database, evidence and retained copies live outside the root. This is a closed collection, with no inference of absence in an arbitrary provider listing.

Close hides the window. Pause preserves the queue. Worker exit leaves the registration and sealed session in place. Online data can be unavailable until reconnection. Explicit disconnection requires an empty queue and a verified ordinary copy of every managed file. Recovery validates the original approval, generation, registration, root identity and retirement manifest. Failed checks leave the data for review. Never use uninstall to resolve an interrupted disconnect.

Atomic file replacement requires an explicit second inspection of the changed identity and both versions. The client records lineage separately from a confirmed transfer. Changed or missing reader evidence blocks access and preserves the competing observations. A new identity at the same path does not establish intent.

### Production admission

The worker reports negative checks using its actual broker process token, backend capabilities and durable state. A clean result for one check grants no rights. Production activation remains disabled.

| Requirement | Available evidence | Missing for production |
| --- | --- | --- |
| Directory ownership | Direct lab binding and NTFS checks | General root selection and provider handoff |
| Inventory | Approved experiment members | Complete, consistent arbitrary traversal |
| Discovery | Budgeted polling | Durable changes or verified reconciliation |
| Versions | Object metadata and verified bodies | Immutable reads and atomic mutation conditions |
| Network | Restricted routes | Independently enforced egress policy |
| Process separation | Token user comparison | Distinct principal, authenticated IPC and enforced access policy |
| Durable authority | Session seal and paired journals | Independent rollback witness |
| Recovery | Phase checks and retirement manifest | Full crash matrix including ambiguous provider state |
| Local-only data | Refuse pending disconnect or uncertain replacement | Independent recovery of every unconfirmed copy |
| Deployment | Disposable installation exercises | Direct-root upgrade, reconnect and removal under faults |

Evaluate a separate broker identity and narrowly scoped [pipe access](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipe-security-and-access-rights), restricted client [AppContainer](https://learn.microsoft.com/en-us/windows/win32/secauthz/appcontainer-isolation) compatibility and enforceable [network policy](https://learn.microsoft.com/en-us/windows/win32/fwp/windows-filtering-platform-start-page) on disposable systems first. Test denial of secret access and direct egress, broker shutdown and removal of test-only policies. Same-user protection cannot establish those guarantees.

## Directory and reader continuity

An external directory selection must match the enrolled path, volume and directory identity, paired reference tree and permitted remote prefix. A folder picker alone grants no access. The local enrollment binds the user context and does not isolate processes running as the same user. Preview rows are read in pages. Keep reference data and recovery records outside the root.

For a changed admitted file, compare the previous evidence, residency, local identity and queue. Verify the complete new body, preserve the previous resident bytes, drain the reader epoch and journal intent before invalidation. The replacement must keep the file identity. Advance the admission and continuous baseline before enabling a fresh reader. A pending transition blocks normal restart. Keep local edits, pinned data and unprovable partial revisions for review. A missing member is never an instruction to remove data.

An editor can qualify for automatic review only with a witnessed same-directory GUID temporary file, a rename onto the known target, consistent parent and file identities, an unchanged pair and a fresh remote check. Other replacements still need explicit review. Remote mutation receipts remain subject to independent verification.

The five admission levels evaluate inspection, selective conversion, hydration, conditional editing and full synchronization separately. An unmet capability at a higher level need not prohibit assessment of a lower one. None of these evaluations grants production access. The disposable Windows principal and pipe exercise uses synthetic material. It does not enforce client egress or provide an independent rollback witness.

## Inspection and retirement

An unexpected stale challenge response blocks mutations. A separate operator observation after the dispatch window can recheck the approved tree, retained bytes, object metadata and trash inventory. If unchanged, it may enable only observation of the library and verified reads of other objects. The challenged path stays excluded and the receipt stays unresolved. No write, replay, second challenge or deletion follows from this state. An unrecognized numeric status is retained separately from a validated receipt.

An initialized library can outlive the original removal marker. The broker verifies the settled journal chain, waits through the entire recorded dispatch window plus the reported retention period (at least seven days), and checks the original capacity and retention fingerprint. It still requires the exact parent, independent object absence, a closed trash page and every subsequent retirement record. This distinguishes an aged observation from a fresh receipt. It cannot identify why an old entry disappeared. Missing evidence for a subsequent retirement still stops the session.

The enrolled workspace selector opens a separate inspection window. It does not start the sync scheduler, register a root or approve an adoption plan. A single-use pipe checks the peer identity and process and accepts two ordered metadata requests. The broker front derives the prefix from the enrollment, never from a pipe payload. Compare the two broker observations around the local scan. Report matching hashes separately from evidence of completeness. Restricted objects stay unverified. Pausing preserves the in-process cursor. Cancellation or a lost connection requires fresh observations. A temporary SQLite report bounds the preview. No report can grant additional capabilities.

| Tier | Allowed after independent authorization | Boundaries and failure behavior |
| --- | --- | --- |
| A | Observe enrolled metadata and hash regular local files | Require authenticated IPC, distinct principal, enforced egress and a rollback witness. Revoke the grant or interrupt the reader to stop. Never hydrate, register or infer absence. |
| B | Convert an explicitly authorized subset | Require root continuity, sole-copy checks, deployment evidence and no outstanding unsafe intent. Stop on identity change. Preserve the journal for recovery. |
| C | Deliver verified content to an admitted reader | Require reliable version binding. Retire old reads before changing epochs. Keep local bytes on uncertainty. |
| D | Submit a scoped conditional change | Require validated conditions and separate grants. Reserve first. Observe independently and hold ambiguous receipts without replay. |
| E | Propagate complete changes | Require inventory and change evidence plus protected deletion and move semantics. Missing observations cannot grant removal. |

These are negative gates. A passing hosted fixture never unlocks a deployed tier. The hosted application test uses a real reader process under a service identity, a synthetic privileged data source, process-specific outbound denial and an ACL-protected pipe. A process rule alone cannot contain child processes or protect credentials accessible under a shared user. A future witness must hold a monotonically increasing signed journal position outside both local ledgers and reject older or forked tips before issuing new grants.

Removal trials require designation before creation, a later replacement, two locally preserved versions, independent current readback, a spent stale-condition challenge and a separate operation ID. Only a positive receipt plus independent absence, exact surviving membership and an attributable trash observation can advance the committed catalog. An unanswered operation cannot be dispatched again. A trash timestamp does not establish body recoverability. Preserve older records and independent backups. The desktop can display a historical remote receipt but cannot request a deletion through the sync protocol.
