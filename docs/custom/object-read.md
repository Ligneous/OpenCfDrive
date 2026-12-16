# Independent FilesInfo acceptance

Object-read uses the [B-read](koofr.md#b-read) catalog and JSON ambiguity checks. It needs no rclone or desktop client. Offline mode uses an in-memory transport. No account data or credentials in fixtures, artifacts, shell history or shared logs. Tests use a TLS recorder with a private fixture root and no host trust changes.

The default build cannot capture. Building the reviewed commit with the objectread tag enables only a separately authorized read. The sealed scope covers the origin, native mount constraints, independently known user and mount, exact catalog and ordered GET targets. Scope computation is offline. The seal guards against mistakes and can be repeated. It is not an external authorization boundary. The private launcher pins the binary, clears inherited environment variables, uses stdin and requires an independent confirmation. Use an isolated, trusted session without recordings. Passwords can exist briefly in memory. Revoke the dedicated password immediately after exit, including failures. No permission to run against an account follows from building or passing tests.

## Evidence contract

1. GET the current user on the fixed HTTPS origin and verify the expected ID and email.
2. GET the independently selected mount. Check ID, hosted device type, primary, online, non-shared, owner and READ.
3. GET the exact synthetic catalog listing. Require all 1,003 known names, sizes, MD5 values and positive millisecond timestamps.
4. GET FilesInfo for the empty sample.
5. GET FilesInfo for the non-empty original sample.
6. GET the same listing and compare the entire member set and versions, independent of order.

The [SDK request format](https://github.com/koofr/go-koofrclient/blob/cbd7fc9ad6a6/client_files.go) is a reference. The same profile as the native adoption probe requires the independent response itself to contain path, name, type, size, hash and modified, with the exact absolute path and parent. No path reconstruction or fallback. A missing field is an acceptance failure even if the server normally omits it. Successful observations cannot rule out ABA changes or prove a snapshot, general completeness, atomic writes or adoption safety.

Only fixed GETs, no bodies, redirects, proxy inheritance, connection reuse, automatic retry, arbitrary targets or content routes. Sequential requests, TLS 1.2 or later, one minute total, 16 KiB per small reply, 1 MiB per listing, 2 MiB cumulative body budget plus a single overflow detection byte. Stop on unexpected status, framing, partial content, malformed or duplicate JSON, identity drift or field disagreement. Output contains only check labels, counters and disposition. All real results stay private.

## Reproduction

With an independently verified Go 1.27.5 Windows amd64 toolchain and the pinned module cache, use PowerShell 7.4+ and the reviewed checkout. Run `scripts/custom/Build-KoofrObjectRead.ps1 -Revision <full-commit>`. Compare the ZIP and each member against an independent build. Extract into a fresh private directory outside synchronization. Invoke the packaged launcher without arguments for offline verification. Run both `go test -mod=readonly ./cmd/objectread` and `go test -mod=readonly -tags objectread ./cmd/objectread` from the Go module for TLS tests. Do not publish the private package or evidence.

## Owner observation and four-request diagnostic

The owner verified the package from `7ae6402ce64627d4b59d477f764e5c979ff3caf2`. Offline checks passed. The live run passed identity, mount and the known 1,003-member catalog. The empty file returned HTTP 200 but failed strict object evidence checks. The tool stopped before reading the second object or repeating the listing. There were no content requests or writes. The owner revoked the temporary credential. The failed field is unknown. This was a partial run and did not validate FilesInfo for adoption.

Build with `-EmptyDiagnostic` and test with `-tags objectdiag` for the separate Empty-info package. It fixes the sequence to steps 1 through 4 and uses a distinct scope and confirmation. Run the packaged launcher without arguments to rehearse offline. Any real run needs separate authorization, independent identity checks and a fresh dedicated password. Revoke it immediately, even on failure. A matching diagnostic cannot complete the six-request contract.

For each of the six checked fields, the diagnostic emits only a fixed field label, JSON kind (including missing or null), type check, comparison with the listing and reason. A listing path may be unavailable. The independent path must still equal the exact bound target. Case-only hash drift, alternate path forms and possible seconds precision remain failures. No supplied field is repaired from the request. A malformed or ambiguous response stops before comparison. Keep raw results and all scope values private. Request binding and observed parent membership could contribute to a future protected object review, but neither supplies a missing server identity, an immutable version or authority to sync.

## Separate future content check

No content route exists here. A later, independently authorized tool could bracket one two-byte range of the known nine-byte original sample with strict object observations. Require 206, exact Content-Range (bytes 1-2/9), two bytes, no encoding, no redirects and identical observed versions. Reject a 200 response before reading the body. Limit reads to the expected bytes plus one overflow sentinel and compare against the fixed sample. A server could transmit more before cancellation. Test rejection, truncation, surplus, version drift and cancellation with synthetic responses before any live review. A matching slice does not prove general range support or immutable versions.
