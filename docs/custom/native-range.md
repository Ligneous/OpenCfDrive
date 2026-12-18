# Native synthetic metadata sessions and range contracts

[Native backend](native.md) describes the original per-request identity baseline. This change applies to synthetic read probes only. It carries no write, handoff, registration or live service authority.

## Session boundaries

One probe serializes at most 128 independent FilesInfo requests between two strict parent listings. The owner and hosted primary mount must match before the first listing and again after the second. The metadata client binds the first authentication header for its lifetime. A credential change stops that instance. A probe has a 45-second deadline including waiting, 20 seconds per request and a ceiling of 134 requests. Each listing allows 32 MiB and each other body 16 KiB. These limits bound successful payloads to less than 67 MiB. Any additional batch starts with a new identity check.

Only probe requests reuse the connection. A continuation may not open another socket, including an implicit reconnect following a dropped response. Discard evidence on disconnect, cancellation, failed validation, changed credentials or denied permissions. A later probe must establish fresh evidence. Retain one sequential metadata request at a time per probe and one probe at a time per backend. This conservative limit keeps continuations on the authenticated connection. Competing isolated reads can interrupt a probe and force a fresh review. No evidence is served from an expired session.

The same tests exercise both TLS paths with 128 selected entries from a directory of 1,000 or 10,000 files. CompareOneProbeUnderTheSameWireContract counts requests and connections at the loopback server. The original mode requires 390 requests across 390 connections. Shared mode requires 134 requests across one TLS connection. Both modes check 128 objects, observe both full responses and return incomplete coverage. Each run also measures process-wide allocation deltas and separately writes the observed entries to a new ReportStore as unknown rows. Allocations include the test server and any concurrent work. This measures one batch, not a full directory adoption. Repeated wide listings still cost two responses per batch.

## Returning bytes

Keep a path pin immutable for the backend lifetime. BindVersionAsync compares a reviewed item with independent object and directory evidence and creates a separate reader. Switching an existing placeholder requires the caller to retire stale callbacks and validate the local transition. Binding a reader alone never changes an existing pin.

Require an exact 206 response, one matching Content-Range and length, no encoded body and no multipart or chunked fallback. Hold the requested bytes until metadata is rechecked. Whole-file reads verify MD5. Empty files require the empty digest and return no content request. For partial reads, no independent digest protects those bytes. Repeated metadata cannot rule out ABA or establish an immutable revision. Framing validation concerns the response exposed by the HTTP parser. Extra bytes outside framed HTTP bodies are not reliably observable. Content requests close the connection.

Each backend limits in-flight and delivered file streams together to two and reserves at most 512 MiB of aggregate scratch storage. Preallocate bounded private files with delete-on-close and require a 64 MiB free-space margin. Stream using 64 KiB buffers. Disk exhaustion can still race a space check and must fail the read. Dispose returned streams promptly. Shutdown cancels outstanding work and retires delivered handles. Handle closure on abrupt process exit relies on Windows delete-on-close. No recursive cleanup or enumeration of unrelated temporary files is used. The budget is per backend, not machine-wide.

## Bounded content check

The separate read collector verified HTTP 206, exact intervals and bytes for a small known synthetic object on a live native mount. Explicit whole-object checks also matched the small and empty fixtures. Each plan checks scope, parent membership and object metadata before and after. Keep counters and outcomes only. A whole response to a range request must fail. Application body limits cannot police bytes sent on the wire. Single-use reservations survive restart but do not withstand a same-user rollback of all local state.

The desktop never receives a live credential or captured object. Its random reader clips at EOF and returns at most 1 MiB per call. It can reuse one complete digest-verified file of up to 256 KiB after fresh version checks. Partial reads cannot populate the cache. The hosted CFAPI path keeps its exact-length contract. The sample establishes no general guarantee about ETags, conditional reads, immutable versions or direct cloud hydration.
