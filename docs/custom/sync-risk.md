# P0.2 sync risk review

[SyncRisk](../../OpenCfDrive.Core/CloudFiles/SyncRisk.cs) is an isolated, deterministic assessment with [synthetic tests](../../OpenCfDrive.Tests/SyncRiskTests.cs). No engine, service, queue or database calls it yet. It does not protect an active installation or grant approval.

## Mutation boundaries in the upstream engine

Review [CloudSyncEngine](../../OpenCfDrive.Core/CloudFiles/CloudSyncEngine.cs), [LocalChanges](../../OpenCfDrive.Core/CloudFiles/LocalChanges.cs), [RC](../../OpenCfDrive.Core/Services/RcloneRcClient.cs) and [state storage](../../OpenCfDrive.Core/Storage/SqliteMetadataStore.cs) again when integrating upstream.

| Direction | Observed chain | Gate before any side effect |
| --- | --- | --- |
| Server to local deletions | ListDirectoryAsync returns an empty collection for a missing or non-array list and can omit unparseable records. ListNewRemoteEntriesAsync compares listedPaths to known children, upserts rows and queues a DirectoryDiff. ApplyServerChangesAsync removes that diff before applying it | Distinguish valid empty from invalid or incomplete at the parser. Validate the whole diff before upserts, MarkListed, placeholder creation or dequeue. Revalidate stale asynchronous listings from shell and polling paths |
| Subtree removal | ApplyServerFileDelete can restore unsent changes. ApplyServerDirectoryDelete checks in-flight work and edits, then can delete recursively or call KeepEditedInDeletedFolder and remove other children | Preserve existing conflict and empty-folder exceptions. Expand all descendants including untracked items. Reject inaccessible trees, links, wrong volumes and racing additions. Do not rely on a recursive delete after a separate check |
| Local to server deletions | Watcher and CFAPI notifications enter LocalChanges. SendLocalChangesAsync plans moves, deletes, folders and parallel uploads. HandleRemoteDeleteAsync selects file or directory. State rows can be claimed before server stat or deletion. DeleteRemoteDirectoryAsync iterates tracked descendants, can continue after failures and attempts empty-directory cleanup | Gate before claiming rows or starting a batch. Count affected descendants, verify source and destination versions and account for partial success. Gate empty-directory cleanup separately |
| Renames and moves | RenameRemoteAsync maps a move outside the root to a delete. RenameTrackedAsync and RenameRemoteDirectoryAsync can move remote destinations and update the local mapping | Treat moving out as deletion, inspect destination collisions and include overwritten targets. Check case-only changes, subtree moves, cross-volume changes and fallback uploads |
| Replacements | UploadAsync checks remote stat, may preserve a conflict copy and remove a conflicting local file, apply a server version or call UploadFileAsync. ApplyServerVersionAsync can update a placeholder or replace content. DownloadOver copies over a local target | Validate both versions immediately before execution. Guard conflict copy creation and preservation, upload retries, transfer verification and ambiguous remote outcomes. Require conditional writes or stop if atomicity is essential |
| Space release | ApplyPinStateNow checks local edits and can dehydrate then mark the row. Placeholder updates can also discard resident bytes | Never release dirty, pending or unverified content. Check active reads, pin state, local identity, remote recoverability and post-operation state |
| Startup and retry | DiscoverLocalChanges ignores inaccessible children and queues discovered edits. It cannot prove absence. Deleted and Renamed journal records survive restart. LoadJournal requeues them and Complete removes rows. StepAsync handles completion, locks, offline failures and retry paths | Treat inaccessible or changed roots as unknown. Pause before planner drops, acknowledgement or journal removal. Persist the pause and reconcile interrupted operations before resuming |

## Assessment contract

Evaluate each direction and verified scope separately. Supply a positive baseline, observed source population, expanded action and byte counts, and same-window impact already executed or reserved. A directory operation counts every descendant. A replacing move counts both effects. Use bytes at risk before replacement. Unknown sizes or incomplete expansion must invalidate inventory evidence. The fraction uses actions against baseline items and can exceed one for overlapping effects.

- Block on unknown roots, incomplete inventories, unhealthy backend, stale versions, uncertain replay, unprotected edits, unexpected empty sources, missing baseline, invalid limits or arithmetic overflow. A click cannot override these conditions.
- Require review at inclusive action, byte or fraction thresholds, including combinations across split batches. Tests use example limits only. No production thresholds are set.
- BelowThreshold only describes the supplied window. Existing conflict, preservation, identity and consistency checks still apply. A zero-initialized decision blocks.

RiskWindow serializes in-process reservations against one fixed baseline and policy. Carry prior impact into each planning window. Duplicate operation IDs and changed baselines block. A hold cannot be cleared by submitting a smaller batch. This does not implement durable reservations across processes or restarts. Engine integration still requires a transaction around persisted window accounting and decisions.

## Integration order

1. First harden incoming list validation. Inject missing arrays, malformed entries, duplicates, permissions, empty success, truncation and stale diffs. Require zero deletions, replacements, queue acknowledgements and state loss on uncertainty.
2. Build immutable plans before dispatch in both directions. Reserve per-root impact atomically across workers and a persisted rolling window. Deduplicate stable operation IDs. Re-evaluate on any scope, version, baseline or policy change.
3. Persist pause state and intent before mutation. Stop scheduling risky work while preserving notifications. Never acknowledge a blocked item as successful. Reconcile receipts after crashes and uncertain responses before retry. Bind one-use confirmation to the exact plan, root, account, limit revision and expiry.
4. Audit only local operation IDs, counts, reason flags, decisions and outcomes with limited retention. Verify pause, resume, duplicate replay, in-flight changes and failure recovery in disposable Cloud and Mock environments. Keep real storage out of testing.
