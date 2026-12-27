//go:build windows && writelab

package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"os"
	"path/filepath"
)

// One non-renewable increase. Both quotas are relative to the original
// extension, never to the value of the counter when a build is rebound.
type increment26 struct {
	Parent, Traffic, Journal     [32]byte
	Count, Content, Total, Index int
}

func (m *meter22) limitsDigest() [32]byte {
	if m.increment == nil {
		return digest(m.extension)
	}
	return digest(m.increment)
}

func (m *meter22) loadIncrement(dir, cmd string) error {
	first := filepath.Join(dir, "increment26.dpapi")
	twin := filepath.Join(dir, "library23", "increment26.dpapi")
	if _, err := os.Lstat(first); os.IsNotExist(err) && cmd == "extend26" {
		if _, err = os.Lstat(twin); os.IsNotExist(err) {
			return nil
		}
		return candidateDenied
	}
	a, e := readLabFile(first, 4096)
	b, f := readLabFile(twin, 4096)
	if e != nil || f != nil || !bytes.Equal(a, b) || cmd == "extend26" {
		return candidateDenied
	}
	raw, e := unseal(a)
	var v increment26
	if e != nil || json.Unmarshal(raw, &v) != nil || v.Parent != digest(m.extension) || v.Count < 5078 || v.Count > 6144 || v.Index < 121 || v.Content < 0 || v.Content > m.maxContent() || v.Total < v.Content || v.Total > m.maxTotal() {
		return candidateDenied
	}
	m.increment = &v
	m.valid = checkRevocation(checkRevocation(m.valid, first, sha256.Sum256(a)), twin, sha256.Sum256(a))
	return nil
}

func (j *libraryJournal) extend(dir string) error {
	m := j.meter
	if m.extension == nil || m.increment != nil || m.count < 5078 || m.count > 6144 || m.pending != 0 || !m.valid() || j.load() != nil ||
		!j.head.Initialized || j.head.Index < 121 || j.head.Changes < 49 || j.head.State != "confirmed" && j.head.State != "restricted" {
		return candidateDenied
	}
	v := increment26{digest(m.extension), m.parent, digest(j.head), m.count, m.content, m.total, j.head.Index}
	raw, err := json.Marshal(v)
	if err != nil {
		return candidateDenied
	}
	sealed, err := seal(raw)
	if err != nil || create(filepath.Join(j.dir, "increment26.dpapi"), sealed) != nil ||
		create(filepath.Join(dir, "increment26.dpapi"), sealed) != nil {
		return candidateDenied
	}
	return nil
}
