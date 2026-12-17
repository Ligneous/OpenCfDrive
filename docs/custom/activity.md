# Local activity history

The tray keeps its progress cache and IPC transfer contract. Active files and retry notices stay above the recent section. A bounded set of operation events travels in the optional History field. Operation rows use the event kind and evidence state. Opening Activity shows the same root's local history even when the service is stopped. The synthetic desktop opens its own database.

## Reading operations

History and recent activity default to the latest event for each (backend, scope, operation ID) tuple. The order of events within an operation uses the append sequence even if the wall clock changes. Resolve the latest state across the entire journal before applying state, time and pagination filters. The operation index bounds lookups for each candidate row. The historical event API keeps its existing ungrouped default for audit consumers. The Timeline action isolates all events of the selected operation independently of the current page and filters. Show every event searches the underlying journal. Neither option collapses distinct retries or merges names across scopes. Paging across concurrent writes is a live view, so refresh after a change.

The desktop tray supports one-click inspection, dismissal outside the panel, and a separate shortcut menu. Resume applies only to a user pause. A safety hold still requires independent review. The compatibility flyout aggregates known active transfer rates and remaining progress. Unknown counters stay unavailable. Instantaneous synthetic checks do not invent rates. The synthetic display has no access to credentials or authenticated cloud requests.

## Evidence and boundaries

- ActivityEvent in the per-root SQLite database is append-only. Event IDs are local to one database. Each attempt has an operation ID. Backend, scope, operation ID and state deduplicate repeated notifications. A second, conflicting terminal disposition fails. A queued, running or uncertain record alone never implies completion. Related identifiers can link attempts. The guard journal and adoption tables remain authoritative for restart and review.
- Keep the existing recent-transfer cache independent. AddTransfer writes a separate durable event in the same transaction. Each new attempt may reuse a path. A finished transport keeps the legacy Done state. An unresolved post-upload lookup carries a problem through IPC and the recent cache. The tray shows pending verification and the durable activity stays Unknown. A known received-byte count is distinct from the highest download offset. Missing metrics stay unknown. Do not store every progress tick.
- Guard reservations record review and block decisions. Uncertain or partial guard outcomes can record a pause. An acknowledged move and the new mapping commit together. An acknowledged removal is labeled as a request receipt. A verified absence is distinguished from a preserved item or a local review of a prior reply. Only the guarded local removal paths record confirmed local deletes alongside row removal. A whole removed directory may have one aggregate entry.
- Pin observations are deduplicated by path, NTFS identity and requested residency. A pin is separate from the download. Report reclaimed bytes only after successful dehydration, matching identity, the recall attribute and a positive decrease in measured allocation. This measures the file, not volume-wide free space.
- Adoption records a first committed item in the same transaction. The lab's preview remains a review. Historical rows never authorize sync or replay. A failure can roll back a journal transaction. The UI reports unavailable history and the transfer callback reports a persistence error without turning a completed network transfer into a retry.

## Scale and retention

History is private local data containing logical paths. No upload or automatic export. Searches use an ordinal, case-insensitive literal substring of either path. A filter may require a full scan. Run it off the UI thread with cancellation. Time and category indexes support bounded keyset pages of 75 events. A partial index bounds the tray query even if most events are transfers. The scale test seeds 100,000 synthetic rows in one transaction and checks literal search, both time orders, cancellation and insertion between pages. It does not measure 100,000 independent network operations.

There is no automatic pruning. Existing drive removal and state reset policies can remove the database. A future retention control should show disk use, offer a local size and age target, and remove complete terminal groups only after excluding active holds, unreviewed receipts and references needed for recovery. Keep the original journal regardless of history preferences. Never treat history as a remote snapshot.

## Remaining limits

The initial integration does not infer user intent from Explorer notifications. Remote reply semantics vary. Upload byte counters and transfer cancellation or every retry association are not available on every legacy path. Legacy operations without a guard or committed callback may have no event after interruption. Pin observations can miss changes while offline. History is not a tamper-proof audit or proof of the remote state. Validate high contrast, multiple monitor transitions and all display scales separately on Windows.
