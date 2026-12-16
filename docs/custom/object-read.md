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
