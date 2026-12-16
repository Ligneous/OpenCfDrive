package reservation

import (
	"bytes"
	"crypto/ed25519"
	"crypto/rand"
	"crypto/sha256"
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

type authorization struct {
	Gate               broker
	Permit             permit
	Observation        observation
	Grant, Proof, Body []byte
}

type authorities struct {
	issuer, observer ed25519.PrivateKey
}

func (a authorities) sign(req *authorization) {
	req.Observation.Permit = hash(req.Permit)
	req.Grant = ed25519.Sign(a.issuer, signed("permit", req.Permit))
	req.Proof = ed25519.Sign(a.observer, signed("observation", req.Observation))
}

func setup(t *testing.T) (authorization, authorities, record) {
	t.Helper()
	key := func() ed25519.PrivateKey {
		_, sk, err := ed25519.GenerateKey(rand.Reader)
		if err != nil {
			t.Fatal("test keys")
		}
		return sk
	}
	a := authorities{key(), key()}
	_, genesis := fixture()
	s := scope{hash("account"), hash("build"), hash("run"), "test", "/ocfd-lab-" + strings.Repeat("a", 32)}
	b := broker{t.TempDir(), t.TempDir(), s, hash(genesis), 2, a.issuer.Public().(ed25519.PublicKey), a.observer.Public().(ed25519.PublicKey)}
	if appendRecord(b.Journal, 0, genesis) != nil || appendRecord(b.Witness, 0, genesis) != nil {
		t.Fatal("genesis")
	}
	now := time.Now().Unix()
	target := s.Root + "/check/original"
	body := []byte("new")
	old := snapshot{hash("old listing"), hash("old history"), hash("old trash")}
	after := snapshot{hash("new listing"), hash("new history"), hash("new trash")}
	p := permit{b.MaxOperations, s, b.Genesis, hash("one"), sha256.Sum256(body), "replace", target, target, version{"149603e6c03516362a8da23f624db945", 3, 1700000000123}, 3, now + 60, old, after}
	obs := observation{Head: b.Genesis, Observed: old, Old: p.Old, At: now, Headroom: 100, State: "ready"}
	req := authorization{Gate: b, Permit: p, Observation: obs, Body: body}
	a.sign(&req)
	return req, a, genesis
}

func (r authorization) dispatch(send func(permit, []byte) error) error {
	return r.Gate.dispatch(r.Permit, r.Grant, r.Observation, r.Proof, r.Body, send)
}

func (r authorization) settle(a authorities, obs observation) error {
	return r.Gate.reconcile(r.Permit, r.Grant, obs, ed25519.Sign(a.observer, signed("observation", obs)))
}

func (r authorization) final(t *testing.T, state string) observation {
	t.Helper()
	tip, _, e := r.Gate.head(Digest{})
	if e != nil {
		t.Fatal("read pending")
	}
	o := r.Observation
	o.Head, o.State, o.Final = hash(tip), state, true
	if state == "applied" {
		o.Observed = r.Permit.After
	}
	return o
}

func TestPermitBinding(t *testing.T) {
	req, a, _ := setup(t)
	count := 0
	blocked := func(r authorization) {
		t.Helper()
		if r.dispatch(func(permit, []byte) error { count++; return nil }) == nil || count != 0 {
			t.Fatal("unauthorized dispatch")
		}
	}
	for _, edit := range []func(*authorization){
		func(r *authorization) { r.Permit.Scope.Account = hash("other") },
		func(r *authorization) { r.Permit.Scope.Mount = "other" },
		func(r *authorization) { r.Permit.Scope.Build = hash("other") },
		func(r *authorization) { r.Permit.Source += "/child" },
		func(r *authorization) { r.Permit.Target += "/child" },
		func(r *authorization) { r.Permit.Old.Bytes++ },
		func(r *authorization) { r.Permit.Old.Modified++ },
		func(r *authorization) { r.Permit.Old.MD5 = "" },
		func(r *authorization) { r.Permit.Bytes++ },
		func(r *authorization) { r.Permit.Expiry++ },
		func(r *authorization) { r.Permit.Body = hash("other") },
		func(r *authorization) { r.Permit.Operation = "move" },
		func(r *authorization) { r.Permit.Nonce = hash("other") },
		func(r *authorization) { r.Permit.Previous = hash("other") },
		func(r *authorization) { r.Permit.After.Trash = hash("other") },
		func(r *authorization) { r.Body = []byte("NEW") },
		func(r *authorization) { r.Observation.Headroom++ },
		func(r *authorization) { r.Gate.Issuer = r.Gate.Observer },
		func(r *authorization) { r.Grant = r.Proof },
	} {
		r := req
		edit(&r)
		blocked(r)
	}
	// Even two valid signatures cannot widen the configured scope or permit
	// a stale, incomplete, unfunded or mismatched precondition.
	for _, edit := range []func(*authorization){
		func(r *authorization) { r.Permit.Scope.Account = hash("other") },
		func(r *authorization) { r.Permit.Scope.Mount = "other" },
		func(r *authorization) {
			r.Permit.Target = r.Permit.Scope.Root + "/check/folder"
			r.Permit.Source = r.Permit.Target
		},
		func(r *authorization) { r.Observation.At -= 90 },
		func(r *authorization) { r.Permit.Expiry = r.Observation.At },
		func(r *authorization) { r.Observation.Old.Modified++ },
		func(r *authorization) { r.Observation.Observed.Members = hash("changed") },
		func(r *authorization) { r.Permit.After.Trash = Digest{} },
		func(r *authorization) { r.Observation.Headroom = 0 },
		func(r *authorization) { r.Gate.Witness = r.Gate.Journal },
		func(r *authorization) { r.Gate.MaxOperations++ },
	} {
		r := req
		edit(&r)
		a.sign(&r)
		blocked(r)
	}
}

func TestBrokerCrash(t *testing.T) {
	if os.Args[len(os.Args)-1] == "--consume-test" {
		var r authorization
		if json.NewDecoder(os.Stdin).Decode(&r) != nil {
			os.Exit(7)
		}
		_ = r.dispatch(func(permit, []byte) error { os.Exit(20); return nil })
		os.Exit(21)
	}
	req, a, _ := setup(t)
	exe, e := os.Executable()
	if e != nil {
		t.Fatal("test process")
	}
	race := func(r authorization) int {
		data, err := json.Marshal(r)
		if err != nil {
			return -1
		}
		cmd := exec.Command(exe, "-test.run=^TestBrokerCrash$", "--", "--consume-test")
		cmd.Stdin = bytes.NewReader(data)
		_ = cmd.Run()
		if cmd.ProcessState == nil {
			return -1
		}
		return cmd.ProcessState.ExitCode()
	}
	c := make(chan int, 2)
	for range 2 {
		go func() { c <- race(req) }()
	}
	x, y := <-c, <-c
	if !(x == 20 && y == 21 || x == 21 && y == 20) {
		t.Fatalf("expected exactly one consumption, got %d and %d", x, y)
	}
	if race(req) != 21 {
		t.Fatal("replayed pending request")
	}
	o := req.final(t, "applied")
	for _, edit := range []func(*observation){
		func(o *observation) { o.Observed.Members = hash("renamed") },
		func(o *observation) { o.Observed.Versions = hash("version lost") },
		func(o *observation) { o.Observed.Trash = hash("trash lost") },
		func(o *observation) { o.Final = false },
		func(o *observation) { o.Old.Modified++ },
		func(o *observation) { o.Headroom = 0 },
		func(o *observation) { o.State = "unknown" },
	} {
		invalid := o
		edit(&invalid)
		if req.settle(a, invalid) == nil {
			t.Fatal("unproven settlement")
		}
	}
	if req.settle(a, o) != nil || req.settle(a, o) == nil {
		t.Fatal("finality")
	}
	tip, n, e := req.Gate.head(Digest{})
	if e != nil || n != 3 || tip.Total.Uploaded != 3 || tip.Total.Displaced != 3 || tip.Total.Headroom != 97 ||
		!strings.HasPrefix(tip.Outcome, "applied:") {
		t.Fatal("missing settlement")
	}
	req.Permit.Previous = hash(tip)
	req.Observation.Head = hash(tip)
	a.sign(&req)
	if race(req) != 21 {
		t.Fatal("same nonce under new tip")
	}
	req.Permit.Nonce = hash("second")
	req.Permit.Before = req.Permit.After
	req.Permit.After = snapshot{hash("third listing"), hash("third history"), hash("third trash")}
	req.Permit.Old = version{"22af645d1859cb5ca6da0c484f1f37ea", 3, 1700000000124}
	req.Observation.Old = req.Permit.Old
	req.Observation.Observed = req.Permit.Before
	req.Body = []byte("end")
	req.Permit.Body = sha256.Sum256(req.Body)
	a.sign(&req)
	if race(req) != 20 || req.settle(a, req.final(t, "refused")) != nil {
		t.Fatal("new independent request")
	}
	tip, _, e = req.Gate.head(Digest{})
	if e != nil || tip.Total.Uploaded != 6 || tip.Total.Displaced != 6 || tip.Total.Headroom != 94 {
		t.Fatal("refunded rejected operation")
	}
	req.Permit.Nonce = hash("third")
	req.Permit.Previous = hash(tip)
	req.Observation.Head = hash(tip)
	a.sign(&req)
	if race(req) != 21 {
		t.Fatal("count budget reset after restart")
	}
}

func TestIndependentWitness(t *testing.T) {
	req, a, g := setup(t)
	var sent atomic.Int32
	send := func(permit, []byte) error { sent.Add(1); return nil }
	if req.dispatch(send) != nil || req.settle(a, req.final(t, "applied")) != nil {
		t.Fatal("setup")
	}
	old := t.TempDir()
	if appendRecord(old, 0, g) != nil {
		t.Fatal("setup old prefix")
	}
	for _, path := range []string{old, t.TempDir(), filepath.Join(t.TempDir(), "missing")} {
		for _, journal := range []bool{false, true} {
			r := req
			if journal {
				r.Gate.Journal = path
			} else {
				r.Gate.Witness = path
			}
			if _, _, e := r.Gate.head(Digest{}); e == nil || r.dispatch(send) == nil || sent.Load() != 1 {
				t.Fatal("diverged state accepted")
			}
		}
	}
	// A write interrupted after the independent reservation blocks dispatch.
	if appendRecord(req.Gate.Witness, 3, record{Previous: hash(g)}) != nil {
		t.Fatal("setup split")
	}
	if _, _, e := req.Gate.head(Digest{}); e == nil {
		t.Fatal("split accepted")
	}
}
