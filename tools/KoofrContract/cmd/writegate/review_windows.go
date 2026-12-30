//go:build windows && writelab

package main

import (
	"encoding/json"
	"maps"
	"os"
	"path/filepath"
	"slices"
	"strings"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// Offline review only. A receipt identifies a proposed new creation reviewed
// against an unresolved incident. It is neither a permit nor a journal event.
// No sender accepts this record. The existing global hold remains mandatory.
type incidentReview struct {
	History, Traffic                       [32]byte
	Incident, Remove, Path, Prior, Current string
	Proposal, Target, Hash                 string
	Index, Changes, Requests               int
}

// Caller supplies the head from the verified journal, a separately retained
// checkpoint, two preserved snapshots and the independent current observation.
// Agreement about current bytes can never settle the original request.
func (j *libraryJournal) reviewSeparateCreate(checkpoint [32]byte, first, current []byte,
	observed probe.Catalog, r probe.LibraryRequest) (incidentReview, error) {
	h := j.head
	var denied incidentReview
	if h.State != "challenge-held" || !h.Initialized || h.Disposal == nil ||
		h.Intent.Kind != "challenge-remove" || h.Disposal.Status != 0 || h.Disposal.Sent <= 0 ||
		h.Index < 1 || h.Traffic == ([32]byte{}) || h.Binding == ([32]byte{}) || digest(h) != checkpoint ||
		!maps.Equal(observed, h.Members) || r.Kind != "create" || !r.Validate(h.Members, true) ||
		j.used[r.ID] || len(r.Data) == 0 {
		return denied, candidateDenied
	}
	a := h.Disposal.Permit
	seen := map[string]bool{r.ID: true}
	for _, id := range []string{a.Create, a.Replace, a.Challenge, a.Remove} {
		if !validOperation(id) || seen[id] || j.used[id] != (id != a.Remove) {
			return denied, candidateDenied
		}
		seen[id] = true
	}
	valid := func(m probe.Member, b []byte) bool {
		t := (probe.LibraryRequest{Path: m.Path, Data: b}).Target()
		t.Modified = m.Modified
		return m.Modified > 0 && len(b) > 0 && len(b) <= 1<<20 && t == m
	}
	if h.Intent.ID != a.Challenge || h.Intent.Path != a.Current.Path || h.Intent.Prior == nil ||
		*h.Intent.Prior != a.Current || !probe.SafeRelative(a.Current.Path) ||
		a.First.Path != a.Current.Path || a.First.SHA256 == a.Current.SHA256 ||
		!valid(a.First, first) || !valid(a.Current, current) || j.fresh[a.Create] != a.First ||
		observed[a.Current.Path] != a.Current || !slices.Contains(h.Restricted, a.Current.Path) ||
		r.SHA256 == a.First.SHA256 || r.SHA256 == a.Current.SHA256 {
		return denied, candidateDenied
	}
	for _, p := range h.Restricted {
		key, other := strings.ToLower(r.Path)+"/", strings.ToLower(p)+"/"
		if !probe.SafeRelative(p) || strings.HasPrefix(key, other) || strings.HasPrefix(other, key) {
			return denied, candidateDenied
		}
	}
	return incidentReview{checkpoint, h.Traffic, a.Challenge, a.Remove, a.Current.Path, a.First.SHA256, a.Current.SHA256,
		r.ID, r.Path, r.SHA256, h.Index, h.Changes, h.Requests}, nil
}

// Exclusive creation consumes just the review ID across processes. A torn
// receipt is retained and blocks reuse. Never delete or repair it on retry.
func (v incidentReview) retain(dir string) error {
	if !validOperation(v.Proposal) || !validOperation(v.Incident) || v.History == ([32]byte{}) {
		return candidateDenied
	}
	f, e := os.OpenFile(filepath.Join(dir, "review-"+v.Proposal+".json"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if e != nil {
		return candidateDenied
	}
	if e = json.NewEncoder(f).Encode(v); e == nil {
		e = f.Sync()
	}
	if f.Close() != nil || e != nil {
		return candidateDenied
	}
	return nil
}
