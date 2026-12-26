package reservation

import (
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"path"
	"time"
)

// These first three steps are deliberately separate from the conditional
// mutation API. No caller chooses a destination or supplies an upload stream.
// The dedicated writelab build supplies a fixed transport after admission.
type bootstrapGrant struct {
	Scope                 scope
	Previous, Nonce, Body Digest
	Step, Limit           int
	Expiry                int64
}

type bootstrapView struct {
	Grant, Head, Owner, Tree, Recovery                                        Digest
	Scope                                                                     scope
	Native, Primary, Online, Private, Writable, NoShares, SoleMount, Complete bool
	At                                                                        int64
	Final                                                                     bool
}

type creation struct {
	Folder  bool
	Target  string
	Payload string
}

func initialTree(s scope) [3]creation {
	return [3]creation{{true, s.Root, ""}, {true, s.Root + "/check", ""}, {false, s.Root + "/check/original", "fixture-a"}}
}

// Commit to the canonical folder request or the exact uploaded bytes.
// The request target is fixed separately by the signed scope and step.
func (op creation) digest() Digest {
	if !op.Folder {
		return sha256.Sum256([]byte(op.Payload))
	}
	data, _ := json.Marshal(struct {
		Name string `json:"name"`
	}{path.Base(op.Target)})
	return sha256.Sum256(data)
}

// The independent observer hashes the full sorted experiment tree, including
// file contents. Missing, extra or auto-renamed entries cannot be settled.
func (x smallExperiment) bootstrapHead(g bootstrapGrant, signature []byte, view bootstrapView, proof []byte, final bool) (record, int, error) {
	b := x.Gate
	s := b.Scope
	now := time.Now().Unix()
	if len(b.Issuer) != ed25519.PublicKeySize || len(b.Observer) != ed25519.PublicKeySize || b.Issuer.Equal(b.Observer) ||
		g.Scope != s || s.Account == (Digest{}) || s.Run == (Digest{}) || s.Build == (Digest{}) ||
		x.ProtectedAccount == (Digest{}) || s.Account == x.ProtectedAccount || !mountID.MatchString(x.ProtectedMount) ||
		s.Mount == x.ProtectedMount || !mountID.MatchString(s.Mount) || !name.MatchString(s.Root+"/check/original") ||
		g.Step < 0 || g.Step >= 3 || g.Nonce == (Digest{}) || g.Limit != b.MaxOperations || g.Limit < 3 || g.Limit > 100 ||
		!ed25519.Verify(b.Issuer, signed("provision", g), signature) ||
		!ed25519.Verify(b.Observer, signed("inventory", view), proof) ||
		view.Scope != s || view.Grant != hash(g) || view.Owner != s.Account || !view.SoleMount || !view.Native ||
		!view.Primary || !view.Online || !view.Private || !view.Writable || !view.NoShares || !view.Complete ||
		view.Recovery == (Digest{}) || view.At > now || view.At < now-60 || final != view.Final {
		return record{}, 0, denied
	}
	tree := initialTree(s)
	count := g.Step
	nonce := g.Nonce
	if final {
		count++
		nonce = Digest{}
	} else if g.Expiry <= now || g.Expiry > view.At+60 {
		return record{}, 0, denied
	}
	state, n, err := b.head(nonce)
	if err != nil || view.Head != hash(state) || view.Tree != hash(tree[:count]) ||
		g.Body != tree[g.Step].digest() || state.Total.Headroom <= 0 ||
		state.Total.Displaced != 0 || n != g.Step+1+count {
		return record{}, 0, denied
	}
	return state, n, nil
}

func (x smallExperiment) provision(g bootstrapGrant, signature []byte, view bootstrapView, proof []byte, send func(creation) error) error {
	state, n, err := x.bootstrapHead(g, signature, view, proof, false)
	if err != nil || send == nil || state.Pending != (Plan{}) || g.Previous != view.Head ||
		state.Total.Objects != int64(g.Step) || state.Total.Bytes != 0 || state.Total.Uploaded != 0 ||
		(g.Step > 0 && state.Outcome != fmt.Sprintf("provisioned-%d:%x", g.Step, view.Recovery)) {
		return denied
	}
	op := initialTree(g.Scope)[g.Step]
	size := int64(len(op.Payload))
	total := state.Total
	total.Objects++ // Conservatively charge directories too.
	total.Bytes += size
	total.Uploaded += size
	p := Plan{Nonce: g.Nonce, Binding: hash(g), Version: view.Recovery, Body: g.Body, Operation: "provision", Target: op.Target, After: size, Expiry: g.Expiry}
	if x.Gate.advance(n, record{Previous: g.Previous, Pending: p, Total: total}) != nil ||
		time.Now().Unix() >= g.Expiry || send(op) != nil {
		return denied
	}
	return nil
}

func (x smallExperiment) observeCreation(g bootstrapGrant, signature []byte, view bootstrapView, proof []byte) error {
	state, n, err := x.bootstrapHead(g, signature, view, proof, true)
	if err != nil || state.Pending.Binding != hash(g) || state.Pending.Version != view.Recovery || state.Previous != g.Previous {
		return denied
	}
	return x.Gate.advance(n, record{Previous: view.Head, Settled: hash(state.Pending), Total: state.Total,
		Outcome: fmt.Sprintf("provisioned-%d:%x", g.Step+1, view.Recovery)})
}
