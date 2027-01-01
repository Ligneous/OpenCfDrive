//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strconv"
	"syscall"
	"time"

	"example.org/koofrcontract/internal/reservation"
	probe "example.org/koofrcontract/internal/writeprobe"
)

// Read only the enrollment receipt, never the candidate password. The exclusive
// scope handle is shared with the old broker's session admission protocol.
func withSource35(dir string, use func(pin, libraryEvent, *libraryJournal) error) error {
	scope := filepath.Join(dir, "scope.dpapi")
	buf, e := readLabFile(scope, 16384)
	if e != nil {
		return candidateDenied
	}
	ptr, e := syscall.UTF16PtrFromString(scope)
	if e != nil {
		return candidateDenied
	}
	lock, e := syscall.CreateFile(ptr, syscall.GENERIC_READ, 0, nil, syscall.OPEN_EXISTING, syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if e != nil {
		return candidateDenied
	}
	f := os.NewFile(uintptr(lock), "scope")
	defer f.Close()
	same := make([]byte, len(buf)+1)
	n, e := f.Read(same)
	if e != nil || !bytes.Equal(same[:n], buf) {
		return candidateDenied
	}
	var owner pin
	raw, e := unseal(buf)
	if e != nil || json.Unmarshal(raw, &owner) != nil || !candidateRoot.MatchString(owner.Root) || owner.Empty.Account == ([32]byte{}) || !excludedMount.MatchString(owner.Empty.Mount) || owner.Slots < 6 || owner.Slots > 32 {
		return candidateDenied
	}
	ext, e := readLabFile(filepath.Join(dir, "extension22.dpapi"), 16384)
	var base allowance
	data, err := unseal(ext)
	if e != nil || err != nil || json.Unmarshal(data, &base) != nil || digest(base) != sha256.Sum256(data) {
		return candidateDenied
	}
	old := allowance{Image: base.Image, Policy: base.Policy, Enrollment: sha256.Sum256(raw), PreviousRequests: 256, PreviousMutations: 10, Requests: 2048, Content: 32 << 20, Total: 64 << 20}
	history := filepath.Join(dir, "response-slots")
	slots, err := os.ReadDir(history)
	if err != nil || len(slots) != 512 {
		return candidateDenied
	}
	for i, file := range slots {
		name := fmt.Sprintf("%03d.%s", i/2, []string{"hold", "used"}[i%2])
		if file.Name() != name || !file.Type().IsRegular() {
			return candidateDenied
		}
		s, err := readLabFile(filepath.Join(history, name), 5)
		amount, x := strconv.Atoi(string(s))
		if err != nil || x != nil || amount < 0 || amount > 16384 || i%2 == 0 && amount != 16384 {
			return candidateDenied
		}
		if i%2 == 1 {
			old.PreviousBytes += amount
		}
		old.Past = digest(struct {
			Previous [32]byte
			Value    int
		}{old.Past, amount})
	}
	if old != base || old.PreviousBytes <= 0 {
		return candidateDenied
	}
	// Reconstruct both pre-library namespaces from their original scope.
	previous := reservation.Extension{Initial: reservation.Initial{Directory: filepath.Join(dir, "initial"), Build: owner.Image, Binding: base.Enrollment, Empty: owner.Empty, Candidate: probe.Config{Root: owner.Root}}, Image: base.Image, Policy: base.Policy, Traffic: digest(base)}
	tip, budget, _, err := previous.LibraryAnchor()
	if err != nil {
		return candidateDenied
	}
	m := &meter22{dir: filepath.Join(dir, "slots22"), parent: digest(base), valid: func() bool { return true }, locks: &prefixLocks{dirs: map[string]*os.File{}}}
	defer m.locks.close()
	if loadAllowance24(dir, m, "handoff", base, pin{}, enrollmentPolicy{}) != nil || m.loadIncrement(dir, "handoff") != nil || m.increment == nil || m.load() != nil || m.pending != 0 {
		return candidateDenied
	}
	approval, e := readLabFile(filepath.Join(dir, "extension24.dpapi"), 4096)
	if e != nil || m.readRenewal(dir, approval) != nil || !m.valid() {
		return candidateDenied
	}
	lib := filepath.Join(dir, "library23")
	entry, e := readLabFile(filepath.Join(lib, "journal", "0001.bin"), 1<<20)
	if e != nil {
		return candidateDenied
	}
	plain, e := unseal(entry)
	var first libraryEvent
	if e != nil || json.Unmarshal(plain, &first) != nil || first.Index != 1 || first.State != "bound" || first.Changes != 19 || first.Budget != budget || tip == (reservation.Digest{}) {
		return candidateDenied
	}
	initial := libraryEvent{Binding: first.Binding, Changes: 19, Budget: first.Budget, Members: probe.Catalog{}}
	j := &libraryJournal{dir: lib, meter: m, head: initial}
	if j.load() != nil || j.head.State != "challenge-held" || j.head.Disposal == nil || j.head.Disposal.Status != 0 || !m.valid() {
		return candidateDenied
	}
	return use(owner, initial, j)
}

// The controller pins this complete bill before approval. A new install or
// a changed ledger invalidates the approved digest.
func sourceBill35(owner pin, j *libraryJournal, b binding33, id, image string, until int64) (approval34, error) {
	m := j.meter
	if m == nil || m.extension == nil || m.increment == nil || !m.valid() || m.pending != 0 || !validOperation(id) || !validDigest34(image) ||
		b.Account != owner.Empty.Account || b.Mount != owner.Empty.Mount || b.Root != owner.Root || b.Email == "" || j.head.Disposal == nil || b.Held != j.head.Disposal.Permit ||
		until > b.Issued+900 || until <= b.Issued || b.Issued > time.Now().Unix() || time.Now().Unix() >= until || until > m.extension.Until {
		return approval34{}, candidateDenied
	}
	pair, ok := b.pair()
	if !ok {
		return approval34{}, candidateDenied
	}
	for _, r := range pair {
		if _, err := j.reviewSeparateCreate(digest(j.head), b.First, b.Current, j.head.Members, r); err != nil {
			return approval34{}, candidateDenied
		}
	}
	return approval34{ID: id, Image: image, Request: digest(b), Source: digest(j.head), Origin: m.extension.Origin, Limits: m.limitsDigest(), Before: cursorOf34(m), Until: until}, nil
}
