//go:build windows && writelab

package main

import (
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"testing"
	"time"
)

func TestObservationDeadline(t *testing.T) {
	dir := t.TempDir()
	put := func(name string, b []byte) string {
		p := filepath.Join(dir, name)
		if os.MkdirAll(filepath.Dir(p), 0700) != nil || create(p, b) != nil {
			t.Fatal(name)
		}
		return fmt.Sprintf("%x", sha256.Sum256(b))
	}
	ext := []byte("synthetic allowance")
	now := time.Now().Unix()
	r := observationRenewal{Purpose: "observe-only-v1", Start: 6000, Index: 140, Issued: now - 100, Before: now - 1, Until: now + 300,
		Extension: fmt.Sprintf("%x", sha256.Sum256(ext)), Increment: put("increment26.dpapi", []byte("increase")),
		Anchor: put("slots22/11999.json", []byte("prefix")), Journal: put("library23/journal/0140.bin", []byte("frozen"))}
	put("library23/witness/0140.bin", []byte("frozen"))
	old := allowance24{Until: r.Before, Count: 1858, Index: 61}
	m := meter22{extension: &old, increment: &increment26{}, valid: func() bool { return true }}
	prior := m.limitsDigest()
	raw, _ := json.Marshal(r)
	s, e := protectLab(raw, candidateStore+"/renewal/v1", true)
	if e != nil {
		t.Fatal("seal")
	}
	put("observe-renewal33.dpapi", s)
	if m.readRenewal(dir, ext) == nil {
		t.Fatal("torn")
	}
	put("library23/observe-renewal33.dpapi", s)
	if m.readRenewal(dir, ext) != nil || !m.valid() || m.readDeadline() != r.Until || m.extension.Until != r.Before || m.limitsDigest() != prior || m.maxRequests() != 10240 || m.maxChanges() != 200 {
		t.Fatal("renewal")
	}
	for _, edit := range []func(*observationRenewal){
		func(v *observationRenewal) { v.Start-- }, func(v *observationRenewal) { v.Journal = "bad" },
		func(v *observationRenewal) { v.Until = v.Before + 14*86400 + 1 }, func(v *observationRenewal) { v.Issued = v.Before },
		func(v *observationRenewal) { v.Purpose = "write" }, func(v *observationRenewal) { v.Extension = "other" },
	} {
		changed := r
		edit(&changed)
		if changed.check(dir, now, old, ext) {
			t.Fatal("widened")
		}
	}
	if r.check(dir, r.Until, old, ext) || os.Rename(filepath.Join(dir, "observe-renewal33.dpapi"), filepath.Join(dir, "revoked")) != nil || m.valid() {
		t.Fatal("revocation")
	}
}
