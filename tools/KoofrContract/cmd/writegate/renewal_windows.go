//go:build windows && writelab

package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"time"
)

// This amendment changes only the outer deadline for separately authorized
// observations. It cannot change the original allowance digest, authorize a
// network operation, or extend any old sublease or mutation capability.
type observationRenewal struct {
	Purpose, Extension, Increment, Anchor, Journal string
	Start, Index                                   int
	Issued, Before, Until                          int64
}

func (m *meter22) readDeadline() int64 {
	if m.observationUntil > 0 {
		return m.observationUntil
	}
	return m.extension.Until
}

func (r observationRenewal) check(dir string, stamp int64, old allowance24, sealed []byte) bool {
	if r.Purpose != "observe-only-v1" || r.Before != old.Until || r.Issued <= 0 || r.Issued > stamp ||
		r.Issued >= r.Before || r.Until <= r.Before || r.Until-r.Before > 14*86400 || stamp >= r.Until ||
		r.Start < old.Count || r.Start > 10240-500 || r.Index < old.Index || r.Index > 850 ||
		r.Extension != fmt.Sprintf("%x", sha256.Sum256(sealed)) {
		return false
	}
	match := func(name, expected string, limit int64) bool {
		b, e := readLabFile(filepath.Join(dir, name), limit)
		return e == nil && fmt.Sprintf("%x", sha256.Sum256(b)) == expected
	}
	return match("increment26.dpapi", r.Increment, 4096) &&
		match(filepath.Join("slots22", fmt.Sprintf("%04d.json", 2*r.Start-1)), r.Anchor, 512) &&
		match(filepath.Join("library23", "journal", fmt.Sprintf("%04d.bin", r.Index)), r.Journal, 1<<20) &&
		match(filepath.Join("library23", "witness", fmt.Sprintf("%04d.bin", r.Index)), r.Journal, 1<<20)
}

func (m *meter22) readRenewal(dir string, sealed []byte) error {
	const filename = "observe-renewal33.dpapi"
	a, b := filepath.Join(dir, filename), filepath.Join(dir, "library23", filename)
	_, e := os.Lstat(a)
	_, f := os.Lstat(b)
	if os.IsNotExist(e) && os.IsNotExist(f) {
		return nil
	}
	x, e := readLabFile(a, 4096)
	y, f := readLabFile(b, 4096)
	if e != nil || f != nil || !bytes.Equal(x, y) {
		return candidateDenied
	}
	plain, e := protectLab(x, candidateStore+"/renewal/v1", false)
	var r observationRenewal
	if e != nil || json.Unmarshal(plain, &r) != nil || !r.check(dir, time.Now().Unix(), *m.extension, sealed) {
		return candidateDenied
	}
	m.observationUntil = r.Until
	h := sha256.Sum256(x)
	m.valid = checkRevocation(checkRevocation(m.valid, a, h), b, h)
	return nil
}
