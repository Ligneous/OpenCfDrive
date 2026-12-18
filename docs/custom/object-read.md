# Independent FilesInfo acceptance

Object-read uses the [B-read](koofr.md#b-read) catalog and JSON ambiguity checks. It needs no rclone or desktop client. Offline mode uses an in-memory transport. No account data or credentials in fixtures, artifacts, shell history or shared logs. Tests use a TLS recorder with a private fixture root and no host trust changes.

The default build cannot capture. The objectread and objectdiag tags preserve the historical interactive checks. Their seals, prompts and one-run credentials do not authorize automation. The metaread profile below uses a separate launcher and grant. No permission to run against an account follows from building or passing tests.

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

The owner verified the package from `7ae6402ce64627d4b59d477f764e5c979ff3caf2`. Offline checks passed. The live run passed identity, mount and the known 1,003-member catalog. The empty file returned HTTP 200 but failed strict object evidence checks. The tool stopped before reading the second object or repeating the listing. There were no content requests or writes. The owner revoked the temporary credential. That run did not identify the failed field or validate FilesInfo for adoption.

Build with `-EmptyDiagnostic` and test with `-tags objectdiag` for the separate Empty-info package. It fixes the sequence to steps 1 through 4 and uses a distinct scope and confirmation. Run the packaged launcher without arguments to rehearse offline. Any real run needs separate authorization, independent identity checks and a fresh dedicated password. Revoke it immediately, even on failure. A matching diagnostic cannot complete the six-request contract.

For each of the six checked fields, the diagnostic emits only a fixed field label, JSON kind (including missing or null), type check, comparison with the listing and reason. A listing path may be unavailable. The independent path must still equal the exact bound target. Case-only hash drift, alternate path forms and possible seconds precision remain failures. No supplied field is repaired from the request. A malformed or ambiguous response stops before comparison. Keep raw results and all scope values private. Request binding and observed parent membership could contribute to a future protected object review, but neither supplies a missing server identity, an immutable version or authority to sync.

The owner subsequently verified the four-request build from `067f0e8`. Its offline rehearsal passed. The live empty object response omitted path. Name, type, size, hash and modified matched the observed list row. The strict tool correctly stopped. The owner revoked the temporary credential. This diagnoses the observed response shape for one known object. Neither the original strict six-request check nor the nonempty object was validated by this diagnostic.

## Automated metadata profile

The pinned [Go SDK FileInfo model](https://github.com/koofr/go-koofrclient/blob/cbd7fc9ad6a6/api_scheme.go) uses a string for Path. It cannot distinguish an omitted field from an explicit null or empty string after ordinary decoding. Keep the raw JSON checks. The SDK's FilesInfo call selects a target through the mount and the path query. This request supplies a different kind of evidence from a path returned by the server.

Build `./cmd/objectread` with the `metaread` tag alone. Run `go test -mod=readonly -count=1 -tags metaread ./cmd/objectread` for adversarial synthetic TLS tests. No arguments run a closed fixture with an absent path for the empty item and a present path for the original. The second shape is illustrative. The launcher must keep the default rehearsal separate from live evidence.

Only the dedicated local controller should invoke `--authorized-metadata`. It must independently approve the account, owner, primary hosted device, catalog, executable and remaining cumulative budget before passing a single bounded input over an inherited pipe. The collector recomputes the scope digest using its executable hash. A digest detects input mix-ups but cannot authenticate a same-user caller. Never log pipe data, account fields, hashes, grants or response text. Keep credentials out of arguments, shell history, project files, inherited environment, CI and the desktop client. Memory may retain copies until process exit. Local revocation and remote credential revocation are separate actions.

The order and budgets above also apply to the automated six GETs. The collector checks the exact mount name in addition to ownership and permissions. Each list must match the entire fixed catalog, with unique expected names, typed sizes, fixture digests and plausible millisecond timestamps. Each object must match its unique parent-list member. A returned path must equal the full absolute target. Explicit null, empty, aliased, encoded or mismatched paths stop the run. A missing path is admissible only as target-bound metadata for the two fixed requests in this bracketed experiment. Any conflicting optional ID or version hints invalidate the comparison.

Only after the second list agrees does the collector report each path basis as `server` (independently returned) or `target` (the request and observed membership only). Failures leave both at `none`. Missing path never acquires a fabricated response value. A successful run verifies observations and advertised digests only. No file bytes were checked, no arbitrary directory is certified, and no adoption, content read, writes or sync start are enabled. A response served from the wrong directory with identical metadata and no independent path or ID remains indistinguishable. Stop on ambiguity, unexpected responses, scope mismatch or credential rejection. Never retry implicitly.

The scoped collector from `5b86dd2` completed one authorized live sequence. Both known objects omitted path. Each matched all five metadata fields and its unique observed parent member across the two catalog checks. Both results have target evidence only. No content requests or mutations were made. This narrower observation does not change the earlier strict failure or validate the product transport.

## Separate future content check

No content route exists here. A later, independently authorized tool could bracket one two-byte range of the known nine-byte original sample with strict object observations. Require 206, exact Content-Range (bytes 1-2/9), two bytes, no encoding, no redirects and identical observed versions. Reject a 200 response before reading the body. Limit reads to the expected bytes plus one overflow sentinel and compare against the fixed sample. A server could transmit more before cancellation. Test rejection, truncation, surplus, version drift and cancellation with synthetic responses before any live review. A matching slice does not prove general range support or immutable versions.
