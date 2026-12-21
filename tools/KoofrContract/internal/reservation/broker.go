package reservation

import (
	"crypto/ed25519"
	"encoding/json"
	"fmt"
	"os"
	"regexp"
	"time"
)

// Offline B-write protocol. A host supplies pinned keys, scope and two
// independently provisioned stores. Untrusted callers supply neither paths
// to the stores nor a URL. This conditional path has no live sender.
type scope struct {
	Account, Build, Run Digest
	Mount, Root         string
}

type version struct {
	MD5             string
	Bytes, Modified int64
}

type snapshot struct {
	Members, Versions, Trash Digest
}

func (s snapshot) complete() bool {
	return s.Members != (Digest{}) && s.Versions != (Digest{}) && s.Trash != (Digest{})
}

type permit struct {
	OperationCap              int
	Scope                     scope
	Previous, Nonce, Body     Digest
	Operation, Source, Target string
	Old                       version
	Bytes, Expiry             int64
	Before, After             snapshot
}

type observation struct {
	Permit, Head Digest
	Observed     snapshot
	Old          version
	At, Headroom int64
	// ready, applied and refused are distinct signed statements.
	// An interrupted request has no final statement.
	State string
	Final bool
}

type broker struct {
	Journal, Witness string
	Scope            scope
	Genesis          Digest
	MaxOperations    int
	Issuer, Observer ed25519.PublicKey
}

// A genesis row and two records per dispatch fit in the legacy ledger.
const maxDispatches = (2*maxObjects - 1) / 2

var mountID = regexp.MustCompile("^[A-Za-z0-9_-]{1,128}$")
var md5Text = regexp.MustCompile("^[0-9a-f]{32}$")

func signed(role string, value any) []byte {
	b, _ := json.Marshal(value)
	return append([]byte("OpenCfDrive/B-write/v1/"+role+"\x00"), b...)
}

func (b broker) verify(p permit, grant []byte, o observation, proof []byte) bool {
	if len(b.Issuer) != ed25519.PublicKeySize || len(b.Observer) != ed25519.PublicKeySize ||
		b.Issuer.Equal(b.Observer) || !ed25519.Verify(b.Issuer, signed("permit", p), grant) ||
		!ed25519.Verify(b.Observer, signed("observation", o), proof) {
		return false
	}
	now := time.Now().Unix()
	s := p.Scope
	if p.OperationCap != b.MaxOperations || s != b.Scope || s.Account == (Digest{}) || s.Build == (Digest{}) || s.Run == (Digest{}) ||
		!mountID.MatchString(s.Mount) || !name.MatchString(p.Target) || p.Source != p.Target ||
		p.Old.Modified <= 0 || !p.Before.complete() || !p.After.complete() || p.Before.Members == p.After.Members ||
		o.Permit != hash(p) || o.At > now || o.At < now-60 {
		return false
	}
	switch p.Operation {
	case "delete", "replace":
		return p.Target == s.Root+"/check/original" && md5Text.MatchString(p.Old.MD5)
	case "rmdir":
		return p.Target == s.Root+"/check/folder" && p.Old.MD5 == "" && p.Old.Bytes == 0
	}
	return false
}

// An independent witness stores the same hash-linked journal. Refuse any
// divergence, including a crash between writes. Never copy one over the other.
func (b broker) head(nonce Digest) (record, int, error) {
	a, e := os.Lstat(b.Journal)
	w, f := os.Lstat(b.Witness)
	if e != nil || f != nil || !a.IsDir() || !w.IsDir() || os.SameFile(a, w) {
		return record{}, 0, denied
	}
	left, n, e := load(b.Journal, b.Genesis, nonce)
	right, m, f := load(b.Witness, b.Genesis, nonce)
	if e != nil || f != nil || left != right || n != m {
		return record{}, 0, denied
	}
	return left, n, nil
}

func (b broker) advance(n int, next record) error {
	if appendRecord(b.Witness, n, next) != nil || appendRecord(b.Journal, n, next) != nil {
		return denied
	}
	tip, index, err := b.head(Digest{})
	if err != nil || index != n+1 || tip != next {
		return denied
	}
	return nil
}

// The exclusive witness slot serializes processes. A successful reservation
// means "possibly sent", including a crash immediately before dispatch.
func (b broker) dispatch(p permit, grant []byte, o observation, proof, body []byte, send func(permit, []byte) error) error {
	if send == nil || !b.verify(p, grant, o, proof) || o.State != "ready" || o.Final || o.Observed != p.Before || o.Old != p.Old ||
		p.Expiry <= time.Now().Unix() || p.Expiry > o.At+60 || p.Bytes < 0 || p.Bytes > fileLimit || int64(len(body)) != p.Bytes ||
		b.MaxOperations < 1 || b.MaxOperations > maxDispatches {
		return denied
	}
	state, n, err := b.head(p.Nonce)
	if err != nil || state.Pending != (Plan{}) || p.Previous != hash(state) || o.Head != p.Previous || n/2 >= b.MaxOperations {
		return denied
	}
	plan := Plan{Nonce: p.Nonce, Binding: hash(p), Version: hash(p.Old), Body: p.Body, Operation: p.Operation, Target: p.Target, Before: p.Old.Bytes, After: p.Bytes, Expiry: p.Expiry}
	budget := state.Total
	budget.Headroom = min(budget.Headroom, o.Headroom)
	payload := append([]byte(nil), body...)
	total, err := charge(plan, budget, payload)
	if err != nil || b.advance(n, record{Previous: p.Previous, Pending: plan, Total: total}) != nil {
		return denied
	}
	if time.Now().Unix() >= p.Expiry {
		return denied
	}
	if send(p, payload) != nil {
		return denied
	}
	return nil
}

// Neither a successful status nor a rejection releases the hold. The observer
// must independently establish finality and check membership and retention.
// A permit may expire while waiting. Settlement never permits another send.
func (b broker) reconcile(p permit, grant []byte, o observation, proof []byte) error {
	if !b.verify(p, grant, o, proof) || !o.Final || o.Old != p.Old || o.Headroom <= 0 {
		return denied
	}
	switch o.State {
	case "applied":
		if o.Observed != p.After {
			return denied
		}
	case "refused":
		if o.Observed != p.Before {
			return denied
		}
	default:
		return denied
	}
	state, n, err := b.head(Digest{})
	if err != nil || state.Pending.Binding != hash(p) || o.Head != hash(state) {
		return denied
	}
	total := state.Total
	return b.advance(n, record{Previous: o.Head, Total: total, Settled: hash(state.Pending), Outcome: fmt.Sprintf("%s:%x", o.State, hash(o))})
}
