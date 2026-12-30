//go:build windows && writelab

package main

import (
	"crypto/ed25519"
	"encoding/json"
	"maps"
	"os"
	"path/filepath"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// Isolated rehearsal only. The witness owns the pinned public key, history
// checkpoint and state directory. None of these are broker request fields.
// One incident can consume at most one proposal, even under a new ID.
type quarantineWitness struct {
	directory               string
	signer                  ed25519.PublicKey
	history, build, traffic [32]byte
	requests                int
	until                   int64
}

type quarantinePlan struct {
	Review                                    incidentReview
	Build, AccountScope, Meter                [32]byte
	Kind, Expected                            string
	Issued, Until                             int64
	RequestStart, Requests, Mutations, Upload int
}

type sealedProposal struct {
	Plan      quarantinePlan
	Signature []byte
}

func (w quarantineWitness) candidate(j *libraryJournal, first, retained []byte, seen probe.Catalog, r probe.LibraryRequest, issued, until int64) (quarantinePlan, error) {
	v, err := j.reviewSeparateCreate(w.history, first, retained, seen, r)
	b := j.head.Budget
	n := len(r.Data)
	if err != nil || !filepath.IsAbs(w.directory) || w.build == ([32]byte{}) || w.traffic == ([32]byte{}) || w.requests < v.Requests || v.Requests < 1 || v.Changes < 1 ||
		w.requests > 10240-500-16 || v.Changes >= 200 || len(seen) >= 100 || n > 1<<20 ||
		b.Objects < 0 || b.Objects >= 100 || b.Bytes < 0 || b.Bytes > (128<<20)-int64(n) ||
		b.Uploaded < 0 || b.Uploaded > (512<<20)-int64(n) || b.Displaced < 0 || b.Displaced > 64<<20 ||
		b.Headroom < int64(n) || issued <= 0 || until <= issued || until > w.until || until-issued > 900 {
		return quarantinePlan{}, candidateDenied
	}
	return quarantinePlan{v, w.build, j.head.Binding, w.traffic, "create", "absent", issued, until, w.requests, 16, 1, n}, nil
}

func (w quarantineWitness) append(id, suffix string, value any) error {
	if !validOperation(id) {
		return candidateDenied
	}
	f, err := os.OpenFile(filepath.Join(w.directory, "isolate-"+id+"."+suffix), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if err != nil {
		return candidateDenied
	}
	if err = json.NewEncoder(f).Encode(value); err == nil {
		err = f.Sync()
	}
	if f.Close() != nil || err != nil {
		return candidateDenied
	}
	return nil
}

// Reservation is the last step before a synthetic dispatch. A crash, a torn
// record or a lost reply consumes the opportunity permanently. There is no
// route from this method to a live transport or the frozen journal writer.
func (w quarantineWitness) consume(j *libraryJournal, first, retained []byte, seen probe.Catalog, r probe.LibraryRequest, proposal sealedProposal, now int64) error {
	p := proposal.Plan
	check, err := w.candidate(j, first, retained, seen, r, p.Issued, p.Until)
	d := digest(p)
	if err != nil || check != p || now < p.Issued || now >= p.Until || len(w.signer) != ed25519.PublicKeySize ||
		!ed25519.Verify(w.signer, d[:], proposal.Signature) {
		return candidateDenied
	}
	return w.append(p.Review.Incident, "reserved", proposal)
}

// Only a separate record can confirm a new receipt. Observation alone is
// retained as evidence of current bytes, never causal evidence of a send.
func (w quarantineWitness) observe(j *libraryJournal, p quarantinePlan, status int, after probe.Catalog, body []byte) (string, error) {
	id := p.Review.Incident
	if !validOperation(id) || digest(j.head) != w.history || p.Review.History != w.history ||
		p.Build != w.build || p.Meter != w.traffic || p.AccountScope != j.head.Binding || len(w.signer) != ed25519.PublicKeySize {
		return "", candidateDenied
	}
	raw, err := readLabFile(filepath.Join(w.directory, "isolate-"+id+".reserved"), 16384)
	var signed sealedProposal
	d := digest(p)
	if err != nil || json.Unmarshal(raw, &signed) != nil || signed.Plan != p ||
		!ed25519.Verify(w.signer, d[:], signed.Signature) {
		return "", candidateDenied
	}
	expected := maps.Clone(j.head.Members)
	target := (probe.LibraryRequest{Path: p.Review.Target, Data: body}).Target()
	target.Modified = after[target.Path].Modified
	expected[target.Path] = target
	state := "unknown"
	if target.Modified > 0 && maps.Equal(expected, after) && len(body) == p.Upload && target.SHA256 == p.Review.Hash {
		state = "observed-only"
		if status == 200 || status == 201 {
			state = "receipt-and-observation"
		}
	}
	if err = w.append(id, "observation", struct {
		Plan, Observed [32]byte
		Status         int
		State          string
	}{d, digest(after), status, state}); err != nil {
		return "", err
	}
	return state, nil
}
