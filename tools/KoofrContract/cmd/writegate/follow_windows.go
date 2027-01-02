//go:build windows && writelab && managed33 && recovery35 && follow35 && !routeprobe35 && !source35 && !metadata28 && !delegate29 && !held28

package main

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"strings"
	"time"

	"example.org/koofrcontract/internal/strict"
	probe "example.org/koofrcontract/internal/writeprobe"
)

const liveBuild35 = true
const vaultPurpose34 = "OpenCfDrive/SCM/observe-pair-v1"

var approvedHistory35 string
var observationID35 string

func main() { serviceMain35() }

// Separate read-only image. The previous reservation is evidence only. The
// controller owns a distinct one-time launch and both original tombstones.
func (a service33) entry(ctx context.Context) uint32 {
	file := func(name string) string { return filepath.Join(a.base, name) }
	raw, e := readLabFile(file("policy.json"), 2048)
	var d deployment33
	if e != nil || json.Unmarshal(raw, &d) != nil || !validOperation(d.ID) || d.ID != observationID35 || d.Version != 36 ||
		!validDigest34(approvedHistory35) || d.Transfer != approvedHistory35 || d.Request != approvedPair35 ||
		d.Until <= time.Now().Unix() || d.Until > time.Now().Unix()+900 {
		return 10
	}
	image, e := readLabFile(file(a.role+".exe"), 64<<20)
	if e != nil || fingerprint33(image) != d.Image {
		return 11
	}
	req, e := readLabFile(file("request.json"), 3<<20)
	var b binding33
	if e != nil || fingerprint33(req) != approvedPair35 || json.Unmarshal(req, &b) != nil || !b.live35() || b.Issued != 0 {
		return 12
	}
	policy := sha256.Sum256(raw)
	active := func(phase string) bool {
		mark, err := readLabFile(file(phase), 80)
		r, x := readLabFile(file("route.json"), 4096)
		p, y := readLabFile(file("policy.json"), 2048)
		return err == nil && x == nil && y == nil && fingerprint33(r) == d.Route && b.routeMatches35(r) &&
			sha256.Sum256(p) == policy && string(mark) == fingerprint33(raw) && ctx.Err() == nil && time.Now().Unix() < d.Until
	}
	other := "Vault"
	if !a.issuer {
		other = "Authority"
	}
	if _, err := os.ReadFile(file(filepath.Join(other, "canary"))); !os.IsPermission(err) {
		return 13
	}
	if active("network-proof") && missingRecord(file("provision")) && missingRecord(file("enabled")) {
		route, e := readLabFile(file("route.json"), 4096)
		if e != nil || fingerprint33(route) != d.Route {
			return 60
		}
		return checkRoute35(ctx, a.issuer, route)
	}
	valid := func() bool { return active("enabled") && missingRecord(file("provision")) }
	provision := active("provision") && missingRecord(file("enabled"))
	if !provision && !valid() {
		return 14
	}
	var cut handoff34
	if a.issuer {
		p, e := readLabFile(file("Import/handoff.json"), 2<<20)
		if e != nil || fingerprint33(p) != approvedHistory35 || json.Unmarshal(p, &cut) != nil || cut.Schema != 34 ||
			cut.Source != digest(cut.Head) || cut.Head.State != "challenge-held" || cut.Head.Disposal == nil ||
			cut.Head.Disposal.Status != 0 || cut.Head.Disposal.Permit != b.Held || cut.Account != b.Account || cut.Scope != b.scope34() ||
			cut.After.Requests != cut.Before.Requests+32 || cut.Base.Until < d.Until || cut.ID == d.ID {
			return 15
		}
	}
	if provision {
		if !a.issuer {
			if a.provisionVault34() != nil {
				return 20
			}
			return 0
		}
		return a.decodeReceipts35(b, cut)
	}
	conn, e := a.channel(ctx, d.ID)
	if e != nil || !valid() {
		return 16
	}
	defer conn.Close()
	if a.issuer {
		if !a.launch34(ctx, policy) || !valid() {
			return 17
		}
		return a.observeBudget35(conn, cut, valid)
	}
	secret, ok, e := a.openVault34(valid)
	defer clear(secret)
	if e != nil || !ok() {
		return 41
	}
	var catalog probe.Catalog
	if json.NewDecoder(io.LimitReader(conn, 2<<20)).Decode(&catalog) != nil || !ok() {
		return 42
	}
	var result readResult35
	cfg := probe.Config{Email: b.Email, Root: b.Root, Password: string(secret), ProtectedAccount: b.ExcludedAccount, ProtectedMount: b.ExcludedMount}
	result.install(&cfg, ok)
	n := probe.Recovery{Config: cfg, Account: b.Account, Mount: b.Mount, Destination: b.Address, Active: ok, ServerKey: b.ServerKey}
	pair, _ := b.pair()
	lane, err := n.ObservePair(ctx, catalog, b.Held.Current, pair)
	result.Observed = err == nil && ok() && result.Calls == 9 && result.Recorded == 9
	result.Lane = lane
	if json.NewEncoder(conn).Encode(result) != nil || !result.Observed {
		return 43
	}
	return 0
}

// Never emit an arbitrary server string, including invalid JSON. The
// diagnostic is independent of the settlement and cannot upgrade it.
func classify35(data []byte) string {
	if len(data) == 0 {
		return "empty"
	}
	var obj map[string]json.RawMessage
	if !strict.UniqueJSON(data) || json.Unmarshal(data, &obj) != nil || obj == nil {
		return "unrecognized"
	}
	for _, key := range []string{"error", "message", "code", "errorMessage", "errorCode", "reason"} {
		var s string
		if json.Unmarshal(obj[key], &s) != nil {
			continue
		}
		switch strings.ToLower(strings.TrimSpace(s)) {
		case "already exists", "file already exists", "file exists", "file_exists", "file_already_exists", "already_exists", "filealreadyexists", "filealreadyexistsexception", "the file already exists.":
			return "exists-text"
		case "conflict":
			return "conflict-text"
		case "bad request", "bad_request":
			return "bad-request-text"
		}
	}
	return "other-json"
}

type receiptSummary35 struct {
	Codes       [2]int
	Lengths     [2]int
	Description [2]string
}

func (a service33) decodeReceipts35(b binding33, cut handoff34) uint32 {
	file := func(s string) string { return filepath.Join(a.base, "Import", s) }
	raw, e := readLabFile(file("result"), 16384)
	var result collisionResult
	if e != nil || json.Unmarshal(raw, &result) != nil || result.State != "unknown" || !result.Sent || result.Winner != -1 ||
		result.Reservation.First != cut.Before.Requests || result.Reservation.After != cut.After.Tip ||
		result.Reservation.Before != cut.Before.Tip || result.Reservation.Changes != cut.Changes || result.Reservation.Slots != 32 ||
		result.Calls != 14 || result.Status != [2]int{200, 400} {
		return 21
	}
	var summary receiptSummary35
	pair, _ := b.pair()
	for i, k := range []string{"0", "1"} {
		buf, x := readLabFile(file("body-"+k), 32768)
		var reply protectedReply
		if x != nil || json.Unmarshal(buf, &reply) != nil || !reply.Evidence.Complete || reply.Evidence.Code != result.Status[i] {
			return 22
		}
		v, x := protectLab(reply.Sealed, receiptPurpose+b.Held.Challenge+pair[i].ID, false)
		if x != nil || len(v) == 0 || v[0] != 1 || len(v) != reply.Evidence.Bytes+1 || sha256.Sum256(v[1:]) != reply.Evidence.Body {
			return 23
		}
		summary.Codes[i] = result.Status[i]
		summary.Lengths[i] = len(v) - 1
		summary.Description[i] = classify35(v[1:])
		if i == 0 {
			var info struct {
				Name, Hash string
				Size       int64
			}
			if strict.UniqueJSON(v[1:]) && json.Unmarshal(v[1:], &info) == nil && info.Name == pair[i].Path &&
				info.Size == int64(len(pair[i].Data)) && info.Hash == pair[i].Target().MD5 {
				summary.Description[i] = "metadata-match"
			}
		}
		clear(v)
	}
	out, _ := json.Marshal(summary)
	if create(filepath.Join(a.base, "Authority", "receipt-summary"), out) != nil {
		return 24
	}
	return 0
}

func (a service33) observeBudget35(conn io.ReadWriter, cut handoff34, valid func() bool) uint32 {
	dir := filepath.Join(a.base, "Authority")
	m := cut.meter(filepath.Join(dir, "slots"), valid)
	m.parent, m.count, m.content, m.total = cut.After.Tip, cut.After.Requests, cut.After.Content, cut.After.Total
	if err := reserveObservation35(m); err != nil {
		return 30
	}
	stamp, _ := json.Marshal(cursorOf34(m))
	if create(filepath.Join(dir, "read-debit"), stamp) != nil || !valid() || json.NewEncoder(conn).Encode(cut.Head.Members) != nil {
		return 31
	}
	var r readResult35
	if json.NewDecoder(io.LimitReader(conn, 2048)).Decode(&r) != nil || !valid() {
		return 32
	}
	out, _ := json.Marshal(r)
	if create(filepath.Join(dir, "read-result"), out) != nil || !r.valid() {
		return 33
	}
	return 0
}
