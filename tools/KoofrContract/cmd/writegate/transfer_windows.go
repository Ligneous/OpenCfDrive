//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// The old authority debits a fixed suffix, never a new grant. The recipient
// may mirror exactly those rows and must reach the same hash before sending.
// No credential, private key or new ceiling is transferred.
type cursor34 struct {
	Tip                      [32]byte
	Requests, Content, Total int
}

func cursorOf34(m *meter22) cursor34 { return cursor34{m.parent, m.count, m.content, m.total} }

type handoff34 struct {
	Schema                  int
	ID, Image, Request      string
	Account, Scope, Source  [32]byte
	Base                    allowance24
	Increase                increment26
	Before, After           cursor34
	Head                    libraryEvent
	Used                    map[string]bool
	Fresh                   map[string]probe.Member
	Changes                 int
	Upload, AtRisk, Objects int64
	Until                   int64
}

func (b binding33) scope34() [32]byte {
	return digest([]string{b.Mount, b.Root + "/library23", b.Email})
}

func (b binding33) amounts34() []int {
	n := 1
	if b.Second != nil {
		n = 2
	}
	limits := make([]int, 16*n)
	for i := range limits {
		limits[i] = 16384
		if i >= 15*n {
			limits[i] = len(b.Order.Data) + 1
			if limits[i] == 16384 {
				limits[i]++
			}
		}
	}
	return limits
}

func (p *handoff34) meter(dir string, valid func() bool) *meter22 {
	return &meter22{parent: p.Before.Tip, count: p.Before.Requests, total: p.Before.Total, content: p.Before.Content,
		dir: dir, valid: valid, extension: &p.Base, increment: &p.Increase}
}

func (p *handoff34) snapshot(dir string, m *meter22) *libraryJournal {
	return &libraryJournal{dir: dir, meter: m, head: p.Head, used: p.Used, fresh: p.Fresh}
}

// Bind the proposed cut to the separately pinned history and traffic tips.
// The independent deployment controller approves these values before export.
func (p *handoff34) valid(b binding33, image, id string) bool {
	raw, err := json.Marshal(b)
	if err != nil || p.Schema != 34 || !validOperation(id) || p.ID != id || p.Image != image || !validDigest34(image) ||
		p.Request != fingerprint33(raw) || p.Account != b.Account || p.Scope != b.scope34() ||
		p.Base.Origin == ([32]byte{}) || p.Increase.Parent != digest(p.Base) ||
		p.Source != digest(p.Head) || p.Head.Disposal == nil || p.Head.Disposal.Permit != b.Held ||
		p.Head.Requests > p.Before.Requests || p.Before.Requests < p.Increase.Count || p.Increase.Count < p.Base.Count ||
		p.Before.Tip == ([32]byte{}) || p.Before.Content < p.Increase.Content || p.Before.Total < p.Increase.Total ||
		p.Before.Total < p.Before.Content || p.Head.Index < p.Increase.Index ||
		p.Until <= time.Now().Unix() || p.Until > b.Issued+900 || p.Until > p.Base.Until {
		return false
	}
	m := p.meter("", nil)
	j := p.snapshot("", m)
	n := 1
	req := []probe.LibraryRequest{b.Order}
	if b.Second != nil {
		if _, ok := b.pair(); !ok {
			return false
		}
		n = 2
		req = append(req, *b.Second)
	}
	for _, r := range req {
		if len(r.Data) == 0 || len(r.Data) > 1<<20 {
			return false
		}
		if _, err := j.reviewSeparateCreate(p.Source, b.First, b.Current, p.Head.Members, r); err != nil {
			return false
		}
	}
	v := p.Head.Budget
	if p.Head.Changes < 1 || p.Changes != p.Head.Changes+n || p.Changes > m.maxChanges() ||
		v.Objects < 0 || p.Objects != v.Objects+int64(n) || p.Objects > 100 || len(p.Head.Members)+n > 100 ||
		p.Upload != int64(len(b.Order.Data)*n) || v.Headroom < p.Upload || v.Bytes < 0 || v.Bytes > (128<<20)-p.Upload ||
		v.Uploaded < 0 || v.Uploaded > (512<<20)-p.Upload || p.AtRisk != int64((n-1)*len(b.Order.Data)) ||
		v.Displaced < 0 || v.Displaced > (64<<20)-p.AtRisk || m.count > m.maxRequests()-500-16*n {
		return false
	}
	for _, limit := range b.amounts34() {
		if !m.fits(limit) {
			return false
		}
		m.pending = limit
		m.parent = digest(usage{m.parent, limit, -1})
		m.parent = digest(usage{m.parent, limit, -2})
		if !m.consume(limit) {
			return false
		}
	}
	return cursorOf34(m) == p.After
}

func validDigest34(s string) bool {
	h, e := hex.DecodeString(s)
	return e == nil && len(h) == 32 && s == hex.EncodeToString(h) && s != fmt.Sprintf("%x", [32]byte{})
}

type approval34 struct {
	ID, Image                       string
	Request, Source, Origin, Limits [32]byte
	Before                          cursor34
	Until                           int64
}

// The caller holds the source session lock. Reopen and verify both complete
// journals and the numbered response chain. Even a torn claim is terminal.
func debit34(initial libraryEvent, dir string, original *meter22, b binding33, approval approval34, stop func(string)) ([]byte, error) {
	return debitSource35(initial, dir, original, b, approval, stop, false)
}

func debitSource35(initial libraryEvent, dir string, original *meter22, b binding33, approval approval34, stop func(string), fence bool) ([]byte, error) {
	if original == nil || original.increment == nil || original.extension == nil || original.pending != 0 ||
		original.valid == nil || !original.valid() || initial.Index != 0 || !filepath.IsAbs(dir) {
		return nil, candidateDenied
	}
	m := &meter22{dir: original.dir, parent: original.extension.Origin, extension: original.extension, increment: original.increment, valid: original.valid}
	m.locks = &prefixLocks{dirs: map[string]*os.File{}}
	defer m.locks.close()
	j := &libraryJournal{dir: dir, meter: m, head: initial}
	if m.load() != nil || j.load() != nil || m.pending != 0 || cursorOf34(m) != approval.Before ||
		approval.Source != digest(j.head) || approval.Limits != m.limitsDigest() || approval.Origin != m.extension.Origin ||
		approval.Request != digest(b) {
		return nil, candidateDenied
	}
	n := 1
	if b.Second != nil {
		n = 2
	}
	p := handoff34{Schema: 34, ID: approval.ID, Image: approval.Image, Request: fmt.Sprintf("%x", approval.Request), Account: b.Account, Scope: b.scope34(),
		Source: approval.Source, Base: *m.extension, Increase: *m.increment, Before: cursorOf34(m), Head: j.head, Used: j.used, Fresh: j.fresh,
		Changes: j.head.Changes + n, Upload: int64(n * len(b.Order.Data)), AtRisk: int64((n - 1) * len(b.Order.Data)), Objects: j.head.Budget.Objects + int64(n), Until: approval.Until}
	end := *m
	for _, v := range b.amounts34() {
		if !end.fits(v) {
			return nil, candidateDenied
		}
		end.parent = digest(usage{digest(usage{end.parent, v, -1}), v, -2})
		end.pending = v
		if !end.consume(v) {
			return nil, candidateDenied
		}
	}
	p.After = cursorOf34(&end)
	if !p.valid(b, p.Image, p.ID) {
		return nil, candidateDenied
	}
	raw, e := json.Marshal(p)
	if e != nil || len(raw) > 2<<20 {
		return nil, candidateDenied
	}
	// Both source directories are retained. Never infer an unused grant from a
	// missing final receipt. The incident key is independent of installation ID.
	if fence {
		// Legacy binaries require a gap-free directory containing only numbered
		// response rows. Permanently retire that allocator before the first
		// debit, under the same exclusive scope lock used by the old gate.
		if create(filepath.Join(m.dir, "allocator-retired"), []byte(fingerprint33(raw))) != nil {
			return nil, candidateDenied
		}
		if stop != nil {
			stop("fenced")
		}
	}
	for _, name := range []string{"witness", "journal"} {
		marker := filepath.Join(dir, "transfer-"+name+"-"+b.Held.Challenge)
		if create(marker, []byte(fingerprint33(raw))) != nil {
			return nil, candidateDenied
		}
		if stop != nil {
			stop(name)
		}
	}
	for _, v := range b.amounts34() {
		if !m.valid() || time.Now().Unix() >= p.Until || m.reserve(int64(v)) != nil {
			return nil, candidateDenied
		}
		if stop != nil {
			stop("reserved")
		}
		if m.append(-2) != nil || !m.consume(v) {
			return nil, candidateDenied
		}
	}
	if cursorOf34(m) != p.After || !m.valid() {
		return nil, candidateDenied
	}
	if stop != nil {
		stop("charged")
	}
	sealed, e := seal(raw)
	if e != nil || create(filepath.Join(dir, "transfer-paid-"+b.Held.Challenge), sealed) != nil {
		return nil, candidateDenied
	}
	return raw, nil
}

// The admin-only cut stays outside the issuer's mutable state. A reinstalled
// program cannot replace this pin or manufacture a matching source receipt.
func (a service33) transfer34(d deployment33, b binding33) (*handoff34, error) {
	if !a.issuer {
		return nil, candidateDenied
	}
	raw, e := readLabFile(filepath.Join(a.base, "Import", "handoff.json"), 2<<20)
	var p handoff34
	if e != nil || fingerprint33(raw) != d.Transfer || json.Unmarshal(raw, &p) != nil || d.Until > p.Until || !p.valid(b, d.Image, d.ID) {
		return nil, candidateDenied
	}
	return &p, nil
}

func (p *handoff34) accept34(dir string, active func() bool) (*libraryJournal, error) {
	// An interrupted import or restarted recipient never receives a second lease.
	if !active() || create(filepath.Join(dir, "claimed"), []byte(p.ID)) != nil {
		return nil, candidateDenied
	}
	folder := filepath.Join(dir, "slots")
	files, e := os.ReadDir(folder)
	if e != nil || len(files) != 0 {
		return nil, candidateDenied
	}
	var m *meter22
	m = p.meter(folder, func() bool {
		if !active() || m.count > p.After.Requests {
			return false
		}
		if m.count == p.After.Requests {
			return m.pending == 0 && cursorOf34(m) == p.After
		}
		return true
	})
	return p.snapshot(dir, m), nil
}
