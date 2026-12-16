// Package reservation models the offline pre-dispatch gate only. No network,
// credential source, live issuer, bootstrap or automatic recovery is provided.
package reservation

import (
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"time"
)

const (
	maxObjects = 5000
	fileLimit  = 256 << 20
	scopeLimit = 2 << 30
	uploads    = 5 << 30
	displaced  = 512 << 20
)

var denied = errors.New("stop and reconcile the experiment")
var name = regexp.MustCompile("^/ocfd-lab-[0-9a-f]{32}/check/(original|folder)$")

type Digest [32]byte
type Plan struct {
	Nonce, Binding, Version, Body Digest
	Operation, Target             string
	Before, After, Expiry         int64
}

type Budget struct {
	Objects, Bytes, Uploaded, Displaced, Headroom int64
}

type record struct {
	Previous Digest
	Pending  Plan
	Total    Budget
	Settled  Digest
	Outcome  string `json:"outcome,omitempty"`
}

func hash(x any) Digest { b, _ := json.Marshal(x); return sha256.Sum256(b) }

func charge(p Plan, b Budget, body []byte) (Budget, error) {
	if !name.MatchString(p.Target) || p.Binding == (Digest{}) || p.Version == (Digest{}) || p.Nonce == (Digest{}) ||
		p.Before < 0 || p.Before > fileLimit || p.After < 0 || p.After > fileLimit || p.Body != sha256.Sum256(body) || int64(len(body)) != p.After ||
		b.Objects <= 0 || b.Objects > maxObjects || b.Bytes < p.Before || b.Bytes > scopeLimit || b.Uploaded < 0 || b.Uploaded > uploads-p.After ||
		b.Displaced < 0 || b.Displaced > displaced-p.Before || b.Headroom <= p.Before || b.Bytes-p.Before > scopeLimit-p.After {
		return Budget{}, denied
	}
	switch p.Operation {
	case "replace", "delete":
		if filepath.Base(p.Target) != "original" || p.Operation == "delete" && p.After != 0 {
			return Budget{}, denied
		}
	case "rmdir":
		if filepath.Base(p.Target) != "folder" || p.Before != 0 || p.After != 0 {
			return Budget{}, denied
		}
	default:
		return Budget{}, denied
	}
	b.Uploaded += p.After
	b.Displaced += p.Before
	b.Headroom -= p.Before
	// Keep a conservative upper bound even if the server rejects a request.
	if p.After > p.Before {
		b.Bytes += p.After - p.Before
	}
	return b, nil
}

// An immutable, externally provisioned genesis binds one independent ledger.
// The trusted issuer supplies the expected plan separately from the wire intent.
// A partial record, unknown acknowledgement or competing writer fails closed.
func Reserve(dir string, genesis Digest, approved, actual Plan, body []byte, now time.Time) error {
	if actual != approved || now.Unix() >= approved.Expiry {
		return denied
	}
	state, next, err := load(dir, genesis, approved.Nonce)
	if err != nil || state.Pending != (Plan{}) {
		return denied
	}
	total, err := charge(approved, state.Total, body)
	if err != nil {
		return err
	}
	return appendRecord(dir, next, record{Previous: hash(state), Pending: approved, Total: total})
}

// Require an independent exact before/after comparison of all registered
// objects, a final outcome and a retention check. A timeout is never final.
type Result struct {
	Plan, ExpectedTree, ObservedTree Digest
	Final, RetentionChecked          bool
}

func Settle(dir string, genesis Digest, result Result) error {
	state, next, err := load(dir, genesis, Digest{})
	if err != nil || state.Pending == (Plan{}) || hash(state.Pending) != result.Plan || !result.Final || !result.RetentionChecked ||
		result.Plan == (Digest{}) || result.ExpectedTree == (Digest{}) || result.ObservedTree != result.ExpectedTree {
		return denied
	}
	return appendRecord(dir, next, record{Previous: hash(state), Total: state.Total, Settled: result.Plan})
}

func load(dir string, genesis, nonce Digest) (record, int, error) {
	files, err := os.ReadDir(dir)
	if err != nil || len(files) == 0 || len(files) > 2*maxObjects {
		return record{}, 0, denied
	}
	var previous record
	for i, file := range files {
		if file.Name() != fmt.Sprintf("%05d.json", i) || !file.Type().IsRegular() {
			return record{}, 0, denied
		}
		data, err := os.ReadFile(filepath.Join(dir, file.Name()))
		var state record
		if err != nil || json.Unmarshal(data, &state) != nil || sha256.Sum256(data) != hash(state) ||
			(i == 0 && (hash(state) != genesis || state.Pending != (Plan{}))) ||
			(i != 0 && (state.Previous != hash(previous) || (i%2 == 1) != (state.Pending != (Plan{})))) ||
			(nonce != (Digest{}) && state.Pending.Nonce == nonce) {
			return record{}, 0, denied
		}
		if i > 0 && i%2 == 0 && (state.Settled != hash(previous.Pending) || previous.Total != state.Total) {
			return record{}, 0, denied
		}
		previous = state
	}
	return previous, len(files), nil
}

func appendRecord(dir string, n int, r record) error {
	f, err := os.OpenFile(filepath.Join(dir, fmt.Sprintf("%05d.json", n)), os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return denied
	}
	b, _ := json.Marshal(r)
	_, err = f.Write(b)
	if err == nil {
		err = f.Sync()
	}
	if f.Close() != nil || err != nil {
		return denied
	}
	return nil
}
