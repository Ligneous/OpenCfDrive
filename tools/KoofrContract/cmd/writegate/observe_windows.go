//go:build windows && writelab

package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"maps"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"time"

	"example.org/koofrcontract/internal/reservation"
	probe "example.org/koofrcontract/internal/writeprobe"
)

// Only provisioned observation binaries reach this entry. No caller-supplied
// verb, URL, filesystem path, credential or body is forwarded to the service.
type observationGrant struct {
	Image, Policy, Anchor, Head, Folder, Binding string
	Start, Limit, Index                          int
	Issued, Until                                int64
}

func (a observationGrant) valid(now int64, image pin, m *meter22, j *libraryJournal) bool {
	if m.increment == nil || m.extension == nil || a.Issued > now || a.Issued <= 0 || now >= a.Until || a.Until > a.Issued+86400 ||
		a.Until > m.extension.Until || a.Start < 1 || a.Start > m.count || a.Start < m.increment.Count ||
		a.Limit < 1 || a.Limit > 480 || a.Start+a.Limit > m.maxRequests()-500 || m.count >= a.Start+a.Limit ||
		a.Index != j.head.Index || a.Image != hex.EncodeToString(image.Image[:]) || a.Policy != hex.EncodeToString(image.Policy[:]) ||
		!probe.SafeRelative(a.Folder) || !j.head.Members[a.Folder].Dir || j.head.Members[a.Folder].Path != a.Folder ||
		j.head.State != "challenge-held" || j.head.Disposal == nil || j.head.Intent.Kind != "challenge-remove" ||
		!slices.Contains(j.head.Restricted, j.head.Intent.Path) || !validOperation(a.Binding) {
		return false
	}
	anchor, e := readLabFile(filepath.Join(m.dir, fmt.Sprintf("%04d.json", a.Start*2-1)), 512)
	head, f := readLabFile(filepath.Join(j.dir, "journal", fmt.Sprintf("%04d.bin", a.Index)), 1<<20)
	return e == nil && f == nil && a.Anchor == probe.Hash(anchor) && a.Head == probe.Hash(head)
}

func observeOnly(dir string, image, parent pin, prior reservation.Extension, m *meter22) error {
	if !observationBuild || m.pending != 0 || !m.valid() {
		return candidateDenied
	}
	tip, budget, since, err := prior.LibraryAnchor()
	if err != nil {
		return candidateDenied
	}
	binding := digest([][32]byte{tip, parent.Image, parent.Policy, prior.Binding})
	j := libraryJournal{dir: filepath.Join(dir, "library23"), meter: m, head: libraryEvent{Binding: binding, Changes: 19, Budget: budget, Members: probe.Catalog{}}}
	if j.load() != nil {
		return candidateDenied
	}
	exe, e := os.Executable()
	if e != nil {
		return candidateDenied
	}
	file := filepath.Join(filepath.Dir(exe), "inspection.dpapi")
	raw, e := readLabFile(file, 8192)
	if e != nil {
		return candidateDenied
	}
	clear, e := unseal(raw)
	var a observationGrant
	if e != nil || json.Unmarshal(clear, &a) != nil || !a.valid(time.Now().Unix(), image, m, &j) {
		return candidateDenied
	}
	check := checkRevocation(m.valid, file, sha256.Sum256(raw))
	m.valid = func() bool { return check() && time.Now().Unix() < a.Until && m.count < a.Start+a.Limit }
	defer func() {
		if m.pending != 0 {
			_ = m.append(-2)
		}
	}()
	if observationVerb == "allocate" {
		return allocate(filepath.Dir(exe), a, prior, m, j.head.Restricted)
	}
	start := m.count
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Minute)
	defer cancel()
	cfg := prior.Candidate
	cfg.Retired = slices.Clone(j.head.Retired)
	var w *probe.Workspace
	if observationVerb == "metadata" {
		w, e = probe.ConnectInspection(ctx, cfg, prior.Empty, a.Folder)
	} else {
		w, e = probe.ConnectLibrary(ctx, cfg, prior.Empty, since, true, &probe.LibraryPool{})
	}
	if e != nil {
		return candidateDenied
	}
	defer w.Close()
	if observationVerb == "audit-held" {
		h := j.head
		v := h.Disposal.Permit.Current
		if h.Intent.ID != h.Disposal.Permit.Challenge || !validOperation(h.Intent.ID) || !strings.HasPrefix(v.Path, a.Folder+"/") ||
			v != h.Members[h.Intent.Path] || v.Path != h.Intent.Path || v.Size <= 0 || v.Size > 1<<20 {
			return candidateDenied
		}
		raw, e := readLabFile(filepath.Join(j.dir, "retained-"+h.Intent.ID+".dpapi"), 2<<20)
		if e != nil {
			return candidateDenied
		}
		backup, e := unseal(raw)
		if e != nil || probe.Hash(backup) != v.SHA256 {
			return candidateDenied
		}
		before, e := w.List(ctx, h.Members)
		if e != nil || !maps.Equal(before, h.Members) {
			return candidateDenied
		}
		body, e := w.Read(ctx, v)
		if e != nil || !bytes.Equal(body, backup) {
			return candidateDenied
		}
		after, e := w.List(ctx, h.Members)
		if e != nil || !maps.Equal(before, after) || !m.valid() {
			return candidateDenied
		}
		fmt.Printf("held unchanged bytes=%d requests=%d remaining=%d unresolved=true\n", len(body), m.count-start, m.maxRequests()-m.count)
		return nil
	}
	first, e := w.Inspect(ctx, j.head.Members, a.Folder)
	if e != nil {
		return candidateDenied
	}
	for _, v := range first {
		if !v.Dir && w.Stat(ctx, v) != nil {
			return candidateDenied
		}
	}
	after, e := w.Inspect(ctx, j.head.Members, a.Folder)
	if e != nil || !maps.Equal(after, first) || w.Stats.ContentBytes != 0 || !m.valid() {
		return candidateDenied
	}
	enc := json.NewEncoder(os.Stdout)
	// The lab journal limits the live account. Only observed MD5 metadata
	// crosses the pipe. The local upload snapshot digest is never exported.
	for _, k := range slices.Sorted(maps.Keys(first)) {
		if k == a.Folder {
			continue
		}
		v := first[k]
		restricted := slices.Contains(j.head.Restricted, k)
		if restricted {
			v.MD5 = ""
		}
		if enc.Encode(struct {
			Path           string
			Dir            bool
			Size, Modified int64
			MD5            string
			Restricted     bool
		}{
			strings.TrimPrefix(k, a.Folder+"/"), v.Dir, v.Size, v.Modified, v.MD5, restricted}) != nil {
			return candidateDenied
		}
	}
	return enc.Encode(struct {
		Binding                    string
		Count, Requests, Remaining int
	}{a.Binding, len(first) - 1, m.count - start, m.maxRequests() - m.count})
}
