//go:build windows && writelab

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"maps"
	"os"
	"path/filepath"
	"slices"
	"time"

	"example.org/koofrcontract/internal/reservation"
	probe "example.org/koofrcontract/internal/writeprobe"
)

// An independently prepared, per-object operator permit, never provided
// through the desktop protocol. Both revisions must already be preserved.
type disposalPermit struct {
	Create, Replace, Challenge, Remove string
	First, Current                     probe.Member
}
type disposal struct {
	Permit       disposalPermit
	Sent         int64
	Status       int
	Unrecognized int    `json:",omitempty"`
	Failure      string `json:",omitempty"`
}

// Designation must predate creation. Neither the normal sync request nor a
// later operator permit can retroactively designate an existing file.
func disposableAtCreation(r probe.LibraryRequest) bool {
	exe, err := os.Executable()
	if err != nil || len(r.Data) == 0 || len(r.Data) > 1<<20 {
		return false
	}
	dir := filepath.Dir(exe)
	var plan struct{ Create, Path, SHA256 string }
	raw, e := readLabFile(filepath.Join(dir, "disposable.json"), 4096)
	if e != nil || json.Unmarshal(raw, &plan) != nil || plan.Create != r.ID ||
		plan.Path != r.Path || plan.SHA256 != r.SHA256 {
		return false
	}
	b, e := readLabFile(filepath.Join(dir, "first.snapshot"), 1<<20)
	return e == nil && bytes.Equal(b, r.Data)
}

func (j *libraryJournal) disposalAllowed(a disposalPermit, r probe.LibraryRequest) bool {
	h := j.head
	v := a.Current
	if !probe.SafeRelative(v.Path) || a.First.Path != v.Path || v.Dir || a.First.Dir || v.Modified <= 0 || a.First.Modified <= 0 ||
		a.First.SHA256 == v.SHA256 || a.First.MD5 == v.MD5 || v.Size < 1 || v.Size > 1<<20 || a.First.Size < 1 || a.First.Size > 1<<20 ||
		j.fresh[a.Create] != a.First || h.Members[v.Path] != v || slices.Contains(h.Restricted, v.Path) ||
		r.Prior == nil || *r.Prior != v || r.Path != v.Path || r.Data != nil || r.SHA256 != "" || j.used[r.ID] || len(r.ID) != 32 ||
		a.Challenge == a.Remove || !j.used[a.Create] || !j.used[a.Replace] {
		return false
	}
	for _, id := range []string{a.Create, a.Replace, a.Challenge, a.Remove} {
		if !validOperation(id) {
			return false
		}
	}
	switch r.Kind {
	case "challenge-remove":
		return r.ID == a.Challenge && h.Disposal == nil && h.State == "confirmed" && h.Intent.ID == a.Replace && h.Intent.Kind == "replace" &&
			h.Intent.Path == v.Path && h.Intent.Prior != nil && *h.Intent.Prior == a.First && h.Intent.SHA256 == v.SHA256
	case "remove":
		return r.ID == a.Remove && h.State == "refused" && h.Disposal != nil && h.Disposal.Permit == a &&
			(h.Disposal.Status == 409 || h.Disposal.Status == 412) && h.Intent.ID == a.Challenge && h.Intent.Kind == "challenge-remove"
	}
	return false
}

func validOperation(id string) bool {
	if len(id) != 32 {
		return false
	}
	for _, b := range id {
		if !(b >= 'a' && b <= 'f' || b >= '0' && b <= '9') {
			return false
		}
	}
	return true
}

// This is an observation, never a recovered receipt. Keep both operation IDs
// consumed or ineligible and deny all new writes, including the real removal.
func (j *libraryJournal) challengeReview(r probe.LibraryRequest) bool {
	h := j.head
	if h.Disposal == nil || h.State != "dispatch" || h.Disposal.Status != 0 ||
		h.Intent.Kind != "challenge-remove" || h.Intent.Prior == nil ||
		r.Kind != "review-challenge" || r.ID != h.Intent.ID || !validOperation(r.ID) ||
		r.Path != "" || r.Prior != nil || r.Data != nil || r.SHA256 != "" {
		return false
	}
	a := h.Disposal.Permit
	return a.Challenge == r.ID && j.used[r.ID] && !j.used[a.Remove] &&
		j.fresh[a.Create] == a.First && a.Current.Path == h.Intent.Path &&
		*h.Intent.Prior == a.Current && h.Members[a.Current.Path] == a.Current &&
		h.Disposal.Sent > 0 && h.Disposal.Sent <= time.Now().Unix()-120
}

func (j *libraryJournal) observeChallenge(ctx context.Context, previous reservation.Extension, since int64) error {
	h := j.head
	v := h.Disposal.Permit.Current
	file := filepath.Join(j.dir, "retained-"+h.Intent.ID+".dpapi")
	raw, err := readLabFile(file, 2<<20)
	if err != nil {
		return candidateDenied
	}
	backup, err := unseal(raw)
	if err != nil || int64(len(backup)) != v.Size || probe.Hash(backup) != v.SHA256 {
		return candidateDenied
	}
	cfg := previous.Candidate
	cfg.Retired = slices.Clone(h.Retired)
	w, err := probe.ConnectLibrary(ctx, cfg, previous.Empty, since, true)
	if err != nil {
		return err
	}
	defer w.Close()
	before, err := w.List(ctx, h.Members)
	if err != nil || !maps.Equal(before, h.Members) {
		return candidateDenied
	}
	body, err := w.Read(ctx, v)
	if err != nil || !bytes.Equal(body, backup) {
		return candidateDenied
	}
	after, err := w.List(ctx, h.Members)
	if err != nil || !maps.Equal(after, before) || w.Stat(ctx, v) != nil {
		return candidateDenied
	}
	h.State = "challenge-held"
	h.Restricted = append(slices.Clone(h.Restricted), v.Path)
	if j.append(h) != nil {
		return candidateDenied
	}
	return removalReceipt(j)
}

func (j *libraryJournal) retire(ctx context.Context, previous reservation.Extension, since int64, r probe.LibraryRequest) error {
	h, m := j.head, j.meter
	if m.increment == nil || !h.Initialized || m.pending != 0 || m.count+750 > m.maxRequests() ||
		m.total+(250*16384)+(2<<20) > m.maxTotal() || m.content+(2<<20)+4 > m.maxContent() {
		return candidateDenied
	}
	if j.challengeReview(r) {
		defer func() {
			if m.pending != 0 {
				_ = m.append(-2)
			}
		}()
		return j.observeChallenge(ctx, previous, since)
	}
	exe, e := os.Executable()
	if e != nil {
		return candidateDenied
	}
	dir := filepath.Dir(exe)
	var a disposalPermit
	raw, e := readLabFile(filepath.Join(dir, "disposal.json"), 8192)
	if e != nil || json.Unmarshal(raw, &a) != nil || !validOperation(a.Remove) {
		return candidateDenied
	}
	before, e := readLabFile(filepath.Join(dir, "first.snapshot"), 1<<20)
	backup, f := readLabFile(filepath.Join(dir, "current.snapshot"), 1<<20)
	if e != nil || f != nil || probe.Hash(before) != a.First.SHA256 || probe.Hash(backup) != a.Current.SHA256 ||
		int64(len(before)) != a.First.Size || int64(len(backup)) != a.Current.Size {
		return candidateDenied
	}
	review := r.Kind == "review-removal" && h.Disposal != nil && h.Disposal.Permit == a && r.ID == h.Intent.ID &&
		h.Intent.Kind == "remove" && r.ID == a.Remove && r.Path == "" && r.Prior == nil && r.Data == nil && r.SHA256 == "" &&
		(h.State == "answered" || h.State == "dispatch")
	if !review && (!j.disposalAllowed(a, r) || h.Changes >= m.maxChanges() ||
		h.Budget.Displaced+a.Current.Size > 64<<20 || h.Budget.Headroom < a.Current.Size) {
		return candidateDenied
	}
	defer func() {
		if m.pending != 0 {
			_ = m.append(-2)
		}
	}()
	cfg := previous.Candidate
	cfg.Retired = slices.Clone(h.Retired)
	if review {
		cfg.Retired = append(cfg.Retired, probe.Retirement{ID: r.ID, Before: a.Current, Dispatch: h.Disposal.Sent})
	}
	w, e := probe.ConnectLibrary(ctx, cfg, previous.Empty, since, true)
	if e != nil {
		return e
	}
	defer w.Close()
	if !review {
		rows, e := w.List(ctx, h.Members)
		if e != nil || !maps.Equal(rows, h.Members) {
			return candidateDenied
		}
		actual, e := w.Read(ctx, a.Current)
		if e != nil || !bytes.Equal(actual, backup) {
			return candidateDenied
		}
		// A separate DPAPI snapshot survives loss of the operator directory.
		sealed, e := seal(actual)
		if e != nil {
			return candidateDenied
		}
		copyPath := filepath.Join(j.dir, "retained-"+r.ID+".dpapi")
		if create(copyPath, sealed) != nil {
			return candidateDenied
		}
		check, e := readLabFile(copyPath, 2<<20)
		if e != nil || !bytes.Equal(check, sealed) {
			return candidateDenied
		}
		next := h
		next.Changes++
		next.State, next.Intent, next.Target = "reserved", r, probe.Member{}
		next.Disposal = &disposal{Permit: a}
		next.Budget.Displaced += a.Current.Size
		next.Budget.Headroom -= a.Current.Size
		if j.append(next) != nil {
			return candidateDenied
		}
		next = j.head
		next.Disposal = &disposal{Permit: a, Sent: time.Now().Unix()}
		next.State = "dispatch"
		if j.append(next) != nil {
			return candidateDenied
		}
		condition := a.Current
		if r.Kind == "challenge-remove" {
			condition = a.First
		}
		code, e := w.ConditionalRemove(ctx, condition)
		if e != nil {
			next = j.head
			d := *next.Disposal
			d.Unrecognized = code
			d.Failure = "unknown"
			switch e.Error() {
			case "remove-response", "remove-transport", "remove-body", "remove-headers", "remove-accounting":
				d.Failure = e.Error()
			}
			next.Disposal = &d
			if j.append(next) != nil {
				return candidateDenied
			}
			return e
		}
		next = j.head
		next.State = "answered"
		next.Disposal = &disposal{Permit: a, Sent: j.head.Disposal.Sent, Status: code}
		if j.append(next) != nil {
			return candidateDenied
		}
		if r.Kind == "challenge-remove" {
			if code != 409 && code != 412 {
				return errors.New("stale-condition-accepted")
			}
			check, e := w.List(ctx, h.Members)
			if e != nil || !maps.Equal(check, h.Members) {
				return candidateDenied
			}
			again, e := w.Read(ctx, a.Current)
			if e != nil || !bytes.Equal(again, backup) || j.mark("refused") != nil {
				return candidateDenied
			}
			return removalReceipt(j)
		}
		if code != 200 && code != 204 {
			return errors.New("removal-refused")
		}
	}
	next := j.head
	expected := maps.Clone(next.Members)
	delete(expected, a.Current.Path)
	after, e := w.List(ctx, expected)
	if e != nil || !maps.Equal(after, expected) {
		return errors.New("removal-tree")
	}
	record := probe.Retirement{ID: a.Remove, Before: a.Current, Dispatch: next.Disposal.Sent}
	history := append(slices.Clone(next.Retired), record)
	if e = w.ConfirmRemoval(ctx, record, history); e != nil {
		return e
	}
	if next.State != "answered" || next.Disposal.Status != 200 && next.Disposal.Status != 204 {
		return errors.New("absence-without-receipt")
	}
	next.Retired = history
	next.Members = after
	next.Budget.Bytes -= a.Current.Size
	// Count of created objects is cumulative. Never refund a spent slot.
	next.State = "confirmed"
	if next.Budget.Bytes < 0 || j.append(next) != nil {
		return candidateDenied
	}
	return removalReceipt(j)
}

func removalReceipt(j *libraryJournal) error {
	return json.NewEncoder(os.Stdout).Encode(struct {
		State                               string
		Status, Remaining, Changes, Retired int
	}{j.head.State, j.head.Disposal.Status, j.meter.maxRequests() - j.meter.count, j.head.Changes, len(j.head.Retired)})
}
