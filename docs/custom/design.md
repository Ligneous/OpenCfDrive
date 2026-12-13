# Integration notes and proposals

[Roadmap](../../ROADMAP.md) · [Baseline](baseline.md) · [Architecture](../architecture.md)

## Code review at v0.7.0

These findings describe upstream source. See the baseline for observed results. Provider behavior on live accounts remains unverified.

| Area | Current behavior | Integration risk |
| --- | --- | --- |
| MainForm.Settings, TrayApp, DriveMonitor, ServiceWatch | WinForms settings, drive changes, service lifecycle, transfers and status. Environment overrides file settings. RC secrets support DPAPI | Changing roots may unregister a drive or discard state. Avoid the ordinary save path during adoption |
| Program and SyncWorker | One service per root. Initializes SQLite, rclone, the engine and the control pipe for status, watch, sync, transfers and stop | Startup may register, write state and sync. Keep preflight independent |
| SyncRootRegistrar, SyncRootConnection, CloudPlaceholderService, CfApi | Shell registration with driver fallback, full population and hydration, pinning and callbacks | Complete callbacks and preserve ranges, identities and in-flight downloads. Mock files cannot verify CFAPI |
| CloudSyncEngine, LocalChanges, SyncScheduler, FolderPollSchedule | FileSystemWatcher and CFAPI events, startup reconciliation, offline replay and per-directory polling | Review duplicate events, self-writes, nested moves, deletion replay and transfers in flight |
| SqliteMetadataStore | WAL. Files stores unique remote paths, local paths, identities, placeholder and sync flags, enumeration state, sizes, timestamps and hashes. Config, PendingChanges and Transfers track settings, queued deletes and renames, and activity | Keep state outside the drive. Test schema upgrades. The queue cannot serve as a complete migration journal |
| RcloneDaemon, RcloneRcClient, RcloneServeClient | Managed rcd with a Job Object, dynamic loopback address, per-run credentials and restart delays of 1/5/15/60 seconds. External RC supported | Reuse fsinfo, list/stat and existing copy, upload, move, delete and directory operations. Range reads use rc-serve. Avoid a separate UI storage stack |
| ServerConnection, UploadRetries, ServiceRestarts | Connectivity checks, recovery, per-path backoff and manual retry. App limits service crash restarts to three per hour | Test denied access, locks, connectivity, process exits and replay separately from missing data |

### Placeholder lifecycle and reconciliation

- FETCH_PLACEHOLDERS lists one directory, excludes pending changes, persists metadata and replies via CfExecute. Both callback and CfCreatePlaceholders paths now submit individual entries. UnreadableItemsCleanup addresses legacy records only.
- FETCH_DATA transfers requested ranges in chunks. Pinning can call CfHydratePlaceholder. ApplyPinStateNow queues unsent edits before release and retries after upload. MarkDehydrated follows successful CfDehydratePlaceholder. Exercise concurrent edits and partial failures.
- Populated directories with local content normally poll every 30 seconds, backing off to 30 minutes. Online-only directories refresh on demand. Startup, reconnection and manual sync prompt reconciliation.
- FileVersions compares size, compatible hashes and timestamps as available. Divergence can preserve a local conflict copy with the server version at the original name. Failed copying preserves the original. Local edits can restore remote deletions. Newer server versions can survive local deletes. Directory deletion operates on known items and tries to remove empty folders. Bulk safeguards require separate work.
- Uploads check versions first. FindWhatArrivedWrongAsync checks missing entries, size and compatible hashes when metadata is available. End-to-end equality is not guaranteed. See the [race between stat and upload](../architecture.md#detecting-conflicts).

## P0 proposals

### Existing adoption constraints

1. [DriveChange.Check](../../OpenCfDrive.Core/Configuration/DriveChange.cs) accepts unchanged mappings. It generally rejects nonempty directories with exceptions for known state and the same normalized remote. Registered roots can be treated as empty based on state counts or missing state. This cannot prove account or content identity.
2. [CloudSyncEngine](../../OpenCfDrive.Core/CloudFiles/CloudSyncEngine.cs) calls DiscoverLocalChanges during normal startup. Recursive discovery can queue uploads and ignore inaccessible items. It cannot provide a complete read-only inventory.
3. UploadAsync may use `SameAsServer(...) || await IsServerContentAsync(...)` for untracked files. Matching size and supported timestamps inside tolerance can bypass the hash check. The tolerance is at least one second. The second path relies on RemoteCapabilities.HashType, remote metadata and a local operations/hashsumfile call. Slow hashes, missing metadata and online-only files may prevent a conclusion.
4. The matching path can upsert synchronized placeholder state before [ConvertToPlaceholder](../../OpenCfDrive.Core/CloudFiles/CloudPlaceholderService.cs) without checking its boolean result. The wrapper can mark in-sync and enable on-demand population without requesting dehydration. Verify the [CFAPI flags](https://learn.microsoft.com/en-us/windows/win32/api/cfapi/nf-cfapi-cfconverttoplaceholder), return value, actual content and recovery together.

### Delivery order

1. **Read-only inventory.** Require stable sources, recoverable backups, verified account, mount and prefix, and no overlapping roots. Treat links, unknown placeholders, incomplete pages and concurrent changes as uncertain. Never start normal sync or register a root during inventory.
2. **Classification.** Use size and time only for screening. Prefer compatible hashes. Keep unmatched and conflicting entries separate. Report counts, bytes, evidence and estimated transfers privately. Never request remote content during preflight.
3. **Hazard controls.** Guard outgoing plans, offline replay and remote reconciliation. Evaluate counts, ratios, bytes, time windows and baseline completeness. Pause on anomalous empty directories, mass overwrites, permission changes or truncated lists. Bind confirmation to an immutable plan and invalidate it on drift. Redact and limit audit retention.
4. **Approved conversion.** Freeze normal sync, persist intent, revalidate both versions and local identity, then convert only verified regular files in place. Check the result, identity, placeholder, full hydration, sync flags and bytes before final Files state. Reconcile journal, disk and remote after interruptions before conversion, before database commit and before cleanup.
5. **Acceptance.** In isolated Cloud tests verify on-demand directories, pinning, release, recall and restart. Matching items require zero uploads and zero content downloads during adoption. Keep unresolved entries outside sync or pause the entire root. Inject locks, listing errors, failed conversion and crashes.


## Read-only preflight

- Define inventory, evidence and failure types with synthetic fixtures first. Expose only directory metadata and hashing of complete local files. Exclude transfer, deletion, rename, registration, database initialization and conversion APIs. Keep results in memory. Explicit export must use a fresh path outside both datasets and state directories.
- Use a recording RC double to allowlist fsinfo and metadata-only list/stat requests. A backend advertising MD5 does not guarantee a usable hash on every mount or entry. Verify metadata availability only on a separately authorized test mount. Avoid slow, missing, malformed or unknown hashes and any operation that could fetch content. No content GET, range read or remote hash fallback. Check local identity and version before and after hashing. Avoid recall. MD5 alone cannot authorize destructive operations.
- Track completion, pagination, permissions, cancellation, timeout and concurrent changes for each directory. A successful response alone cannot rule out omissions. A missing entry under an incomplete parent remains unknown. Do not traverse links, escape the root or recall placeholders.
- Preserve original paths. Detect case, normalization, trailing dot or space, reserved names, length limits, type conflicts, traversal and many-to-one collisions. Report verified matches, different content, local-only, remote-only, path conflicts and unknowns. Different hashes override equal timestamps and sizes. Equal verified content requires no transfer solely due to timestamp differences.
- Inject partial scans, access denials, incorrect hashes, edits, disconnection, repeated pages and cancellation. Compare before and after snapshots and assert zero writes, content requests, database or CFAPI side effects. Reports are advisory. Conversion requires fresh evidence and restart tests.


## P1 research

**Filenames.** Review the [Koofr backend](https://github.com/rclone/rclone/blob/v1.76.1/backend/koofr/koofr.go), [MultiEncoder](https://github.com/rclone/rclone/blob/v1.76.1/lib/encoder/encoder.go) and [encoding options](https://rclone.org/koofr/#koofr-encoding). Fs.fullPath uses FromStandardPath for combined paths, List uses ToStandardName and moves involve both endpoints. InvalidUtf8 does not cover valid supplementary characters. MD5 availability, timestamp precision, forbidden characters and length limits require provider-specific testing.

Explore an opt-in versioned rclone segment codec. Preserve ordinary names, escape the marker itself and pre-scan existing names for ambiguity. Avoid lossy normalization or truncation. Test case, NFC/NFD, combining marks, ZWJ sequences, skin tones, variation selectors, non-BMP characters, marker collisions and length limits. Exercise roots, folders, stat/list, creation, rename, move, delete and range reads. Pin compatible versions and plan rollback. No backend changes yet.

**Activity.** [TransferLog](../../OpenCfDrive.Core/Control/Transfers.cs) tracks uploads and downloads with Active, Waiting, Failed and Done states. Recent activity holds 50 records and may replace earlier entries. Reuse SQLite Transfers, IPC, TrayFlyout and status UI. Audit history needs separate retention. Emit completion events with direction, time, paths, results and errors. Report freed space from allocation deltas or mark it unknown. Separate pin requests from completed transfers. Test filtering, warnings, themes, DPI, keyboard access and restart.

## CI and upstream integration

- [Test](../../.github/workflows/test.yml) accepts main pushes, PRs, dispatch and workflow calls. Its 13 E2E jobs cover Cloud and Mock with WebDAV, S3, Apache, OpenSSH and rclone SFTP plus three Cloud remote variants backed by disposable loopback WebDAV. Other jobs cover unit and contract tests, coverage, both installer architectures and x64 installation and removal. Keep logs, results, uploads and crash dumps free of private material.
- [Release](../../.github/workflows/release.yml) uses version tags or manual input, runs Test, builds and publishes. The repository flows from github.repository through Build-Installer and UpdateRepository. Verify the target, three-part version, notes and assets before any release.
- [TrayApp](../../OpenCfDrive.App/TrayApp.cs) checks installation location. [Updater](../../OpenCfDrive.Core/Updates/Updater.cs) queries releases/latest, selects the architecture, checks length and SHA-256 and offers restart. Local builds without repository metadata disable updates. A project link does not select the update feed.
- Upstream MSI and Bundle identities, install paths, registry entries, settings, update cache and downloaded rclone can overlap. Separate these before testing coexistence. Verify old pending installers, upgrades and both removal orders.
- Compare `git log --left-right --oneline HEAD...upstream/main` and `git diff --stat HEAD...upstream/main` on an integration branch. Review E2E cleanup, state paths, the test wrapper and matrix, then rerun the baseline. Recheck engine and schema for migration, IPC and storage for activity, and identity and update sources for installers.
