//go:build windows && writelab && !metadata28 && !held28 && !delegate29

package main

import (
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"maps"
	"os"
	"path/filepath"
	"strings"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

const receiptPurpose = "OpenCfDrive scoped creation receipt v1/"

type protectedReply struct {
	Evidence probe.PostEvidence
	Sealed   []byte
}

// Issuer-owned policy. The operator signs the exact destination, meter
// cursor and attested create-only contract, independently of the sender.
// No existing writegate command or Reader accepts a recovery envelope.
type recoveryEnvelope struct {
	Proposal                                    sealedProposal
	Account, Scope, Limits, Condition, Manifest [32]byte
	Signature                                   []byte
}

func (p recoveryEnvelope) signed() [32]byte {
	p.Signature = nil
	return digest(p)
}

type recoveryAuthority struct {
	witness    quarantineWitness
	condition  [32]byte
	revoked    func() bool
	checkpoint func(string)
}

type recoveryReservation struct {
	Envelope, Before, After       [32]byte
	First, Slots, Changes, Upload int
}

func (a recoveryAuthority) mark(s string) {
	if a.checkpoint != nil {
		a.checkpoint(s)
	}
}

// The authority, not a request from the desktop, supplies the loaded,
// verified journal and meter under their normal exclusive locks.
func (a recoveryAuthority) execute(ctx context.Context, j *libraryJournal, first, current []byte,
	reviewed probe.Catalog, r probe.LibraryRequest, signed recoveryEnvelope, account, scope [32]byte, sender recoveryPipe) error {
	w := a.witness
	m := j.meter
	p := signed.Proposal.Plan
	id := p.Review.Incident
	key := signed.signed()
	selected := scope
	now := time.Now().Unix()
	if m == nil || m.extension == nil || m.increment == nil || m.pending != 0 || m.count != w.requests ||
		m.parent != w.traffic || m.valid == nil || !m.valid() || a.revoked == nil || a.revoked() || ctx.Err() != nil ||
		!validOperation(id) || strings.Contains(r.Path, "/") || account == ([32]byte{}) ||
		scope == ([32]byte{}) || signed.Account != account || signed.Scope != selected || signed.Manifest != digest(reviewed) || signed.Limits != m.limitsDigest() ||
		a.condition == ([32]byte{}) || signed.Condition != a.condition ||
		len(w.signer) != ed25519.PublicKeySize || !ed25519.Verify(w.signer, key[:], signed.Signature) ||
		p.Requests != 16 || p.Mutations != 1 || p.RequestStart != m.count || p.Until > m.extension.Until ||
		!a.clean(j, signed) || m.total > m.maxTotal()-15*16384-len(r.Data)-2 ||
		m.content > m.maxContent()-len(r.Data)-2 {
		return candidateDenied
	}
	// This target is disjoint and the old hold stays intact. Observation of the
	// actual parent and the held object's current metadata is repeated over TLS.
	r.Data = append([]byte(nil), r.Data...)
	if w.consume(j, first, current, reviewed, r, signed.Proposal, now) != nil {
		return candidateDenied
	}
	a.mark("consumed")
	before := m.parent
	contentLimit := len(r.Data) + 1
	if contentLimit == 16384 {
		contentLimit++
	}
	// The same historical grant meter used by the managed delegation. Each
	// slot stays charged even if the process exits before using it.
	for i := 0; i < 16; i++ {
		charge := 16384
		if i == 15 {
			charge = contentLimit
		}
		if a.revoked() || time.Now().Unix() >= p.Until || m.reserve(int64(charge)) != nil || m.append(-2) != nil || !m.consume(charge) {
			return candidateDenied
		}
	}
	receipt := recoveryReservation{key, before, m.parent, p.RequestStart, 16, j.head.Changes + 1, p.Upload}
	if w.append(id, "charged", receipt) != nil {
		return candidateDenied
	}
	a.mark("charged")
	active := func() bool {
		return ctx.Err() == nil && !a.revoked() && m.valid() && time.Now().Unix() >= p.Issued && time.Now().Unix() < p.Until &&
			m.parent == receipt.After && m.count == p.RequestStart+16 && m.pending == 0 && digest(j.head) == w.history
	}
	calls, content, limit, actual := 0, 0, 0, 0
	rawCode := 0
	sent, complete := false, false
	reserve := func(n int64) error {
		if !active() || limit != 0 || calls >= 16 || n < 1 {
			return candidateDenied
		}
		if n != 16384 {
			if !sent || content != 0 || n != int64(contentLimit) {
				return candidateDenied
			}
			content++
		} else if calls-content >= 15 {
			return candidateDenied
		}
		calls++
		limit = int(n)
		return nil
	}
	charge := func(n int64) error {
		if limit == 0 || n < 0 || n > int64(limit) {
			return candidateDenied
		}
		actual += int(n)
		limit = 0
		return nil
	}
	send := func() error {
		if !active() || sent || limit != 0 || calls != 6 || w.append(id, "dispatch", receipt) != nil {
			return candidateDenied
		}
		sent = true
		a.mark("dispatch")
		return nil
	}
	record := func(e probe.PostEvidence) error {
		if !sent || limit != 16384 || calls != 7 {
			return candidateDenied
		}
		if rawCode == 0 {
			if e.Bytes != 0 || e.Complete || len(e.Payload) != 0 || e.Body != ([32]byte{}) || e.Code < 100 || e.Code > 599 || w.append(id, "headers", e) != nil {
				return candidateDenied
			}
			rawCode = e.Code
			a.mark("headers")
		} else {
			if rawCode != e.Code || len(e.Payload) != e.Bytes || e.Bytes > 16384 || sha256.Sum256(e.Payload) != e.Body {
				return candidateDenied
			}
			// Seal even empty responses, bound to the incident and original bytes.
			sealed, err := protectLab(append([]byte{1}, e.Payload...), receiptPurpose+id, true)
			e.Payload = nil
			if err != nil || w.append(id, "body", protectedReply{e, sealed}) != nil {
				return candidateDenied
			}
			complete = e.Complete
			a.mark("body")
		}
		return nil
	}
	ctx, cancel := context.WithDeadline(ctx, time.Unix(p.Until, 0))
	defer cancel()
	top, b, err := sender.authorize(ctx, dispatchOrder{signed, r, j.head.Disposal.Permit.Current, reviewed}, reserve, charge, send, record)
	ok := err == nil && (rawCode == 200 || rawCode == 201) && complete && active() && calls == 16 && content == 1 && limit == 0
	state := "unknown"
	if ok {
		// Keep unchanged out-of-scope records as prior evidence. Only the
		// immediate parent, held version and new content were re-observed.
		after := maps.Clone(j.head.Members)
		maps.Copy(after, top)
		state, err = w.observe(j, p, rawCode, after, b)
		if err != nil {
			return candidateDenied
		}
		a.mark("observed")
	}
	if w.append(id, "result", struct {
		Reservation             recoveryReservation
		State                   string
		Sent                    bool
		Status, Calls, Received int
	}{receipt, state, sent, rawCode, calls, actual}) != nil || !ok || state != "receipt-and-observation" {
		return candidateDenied
	}
	return nil
}

// A crash may leave a suffix without a final record. Even if the original
// proposal is copied back there is no second dispatch or automatic refund.
func (a recoveryAuthority) clean(j *libraryJournal, s recoveryEnvelope) bool {
	id := s.Proposal.Plan.Review.Incident
	if !validOperation(id) || digest(j.head) != a.witness.history {
		return false
	}
	for _, suffix := range []string{"reserved", "charged", "dispatch", "headers", "body", "headers-0", "headers-1", "body-0", "body-1", "observation", "result"} {
		if !missingRecord(filepath.Join(a.witness.directory, "isolate-"+id+"."+suffix)) {
			return false
		}
	}
	return true
}

func missingRecord(path string) bool { _, e := os.Lstat(path); return os.IsNotExist(e) }

func readReservation(w quarantineWitness, s recoveryEnvelope) (recoveryReservation, error) {
	var r recoveryReservation
	id := s.Proposal.Plan.Review.Incident
	if !validOperation(id) {
		return r, candidateDenied
	}
	b, e := readLabFile(filepath.Join(w.directory, "isolate-"+id+".charged"), 16384)
	if e != nil || json.Unmarshal(b, &r) != nil || r.Envelope != s.signed() || r.Before != w.traffic || r.Slots != 16 || r.First != w.requests || r.After == ([32]byte{}) {
		return recoveryReservation{}, candidateDenied
	}
	return r, nil
}
