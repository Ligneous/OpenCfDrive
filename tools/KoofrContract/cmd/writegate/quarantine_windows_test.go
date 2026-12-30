//go:build windows && writelab

package main

import (
	"crypto/ed25519"
	"maps"
	"os"
	"os/exec"
	"strings"
	"testing"

	probe "example.org/koofrcontract/internal/writeprobe"
)

func TestIsolatedWitness(t *testing.T) {
	id := func(s string) string { return strings.Repeat(s, 32) }
	before, now := []byte("preserved-one"), []byte("preserved-two")
	version := func(b []byte) probe.Member {
		m := (probe.LibraryRequest{Path: "held.md", Data: b}).Target()
		m.Modified = 99
		return m
	}
	a := disposalPermit{id("1"), id("2"), id("3"), id("4"), version(before), version(now)}
	j := libraryJournal{used: map[string]bool{a.Create: true, a.Replace: true, a.Challenge: true}, fresh: map[string]probe.Member{a.Create: a.First},
		head: libraryEvent{Initialized: true, Index: 8, Requests: 40, Changes: 3, Traffic: digest("past"), Binding: digest("synthetic scope"),
			State: "challenge-held", Members: probe.Catalog{a.Current.Path: a.Current}, Restricted: []string{a.Current.Path}, Disposal: &disposal{Permit: a, Sent: 1},
			Intent: probe.LibraryRequest{Kind: "challenge-remove", Path: a.Current.Path, ID: a.Challenge, Prior: &a.Current}}}
	j.head.Budget.Headroom = 10 << 20
	seen := maps.Clone(j.head.Members)
	data := []byte("isolated synthetic document")
	r := probe.LibraryRequest{Kind: "create", ID: id("5"), Path: "other.md", Data: data, SHA256: probe.Hash(data)}
	// A public deterministic fixture key lets separate test processes present
	// exactly the same signature. There is no account or signing key in the CLI.
	key := ed25519.NewKeyFromSeed(make([]byte, ed25519.SeedSize))
	dir := os.Getenv("OCFD_WITNESS_CHILD")
	child := dir != ""
	if !child {
		dir = t.TempDir()
		if protected := os.Getenv("OCFD_WITNESS_RUNNER"); protected != "" {
			if os.Getenv("GITHUB_ACTIONS") != "true" || os.Getenv("LAB_RUNNER") != "github-hosted" {
				t.Fatal("disposable host required")
			}
			dir = protected
		}
	}
	w := quarantineWitness{dir, key.Public().(ed25519.PublicKey), digest(j.head), digest("test build"), digest("current traffic"), 80, 1000}
	issue := func() sealedProposal {
		p, err := w.candidate(&j, before, now, seen, r, 100, 400)
		if err != nil {
			t.Fatal(err)
		}
		h := digest(p)
		return sealedProposal{p, ed25519.Sign(key, h[:])}
	}
	permit := issue()
	reserve := func() error { return w.consume(&j, before, now, seen, r, permit, 123) }
	if child {
		if reserve() != nil {
			os.Exit(19)
		}
		return
	}
	deny := func() {
		t.Helper()
		if reserve() == nil {
			t.Fatal("unexpected approval")
		}
	}
	w.requests--
	deny()
	w.requests++
	j.head.Index--
	deny()
	j.head.Index++
	w.build[0] ^= 1
	deny()
	w.build[0] ^= 1
	w.traffic[0] ^= 1
	deny()
	w.traffic[0] ^= 1
	permit.Plan.Requests++
	deny()
	permit.Plan.Requests--
	permit.Signature[2] ^= 1
	deny()
	permit.Signature[2] ^= 1
	r.Path = "held.md"
	deny()
	r.Path = "other.md"
	r.Kind = "replace"
	deny()
	r.Kind = "create"
	r.ID = a.Challenge
	deny()
	r.ID = id("5")
	r.Data[0] ^= 1
	deny()
	r.Data[0] ^= 1
	if w.consume(&j, before, now, seen, r, permit, 400) == nil {
		t.Fatal("expired")
	}
	codes := make(chan int, 2)
	for i := 0; i < 2; i++ {
		go func() {
			cmd := exec.Command(os.Args[0], "-test.run=^TestIsolatedWitness$")
			cmd.Env = append(os.Environ(), "OCFD_WITNESS_CHILD="+dir)
			if err := cmd.Run(); err == nil {
				codes <- 0
			} else if x, ok := err.(*exec.ExitError); ok {
				codes <- x.ExitCode()
			} else {
				codes <- 100
			}
		}()
	}
	x, y := <-codes, <-codes
	if !(x == 19 && y == 0 || x == 0 && y == 19) {
		t.Fatal("cross-process race", x, y)
	}
	deny()
	after := maps.Clone(seen)
	m := r.Target()
	m.Modified = 123
	after[m.Path] = m
	state, err := w.observe(&j, permit.Plan, 0, after, data)
	if state != "observed-only" || err != nil {
		t.Fatal(state, err)
	}
	if _, err = w.observe(&j, permit.Plan, 200, after, data); err == nil {
		t.Fatal("rewritten observation")
	}
	r.ID = id("6")
	permit = issue()
	deny()
	// An unavailable witness, the protected reserve, or loss of either
	// retained version must block a fresh review before any dispatch.
	w.directory = ""
	if _, err := w.candidate(&j, before, now, seen, r, 100, 400); err == nil {
		t.Fatal("missing witness")
	}
	w.directory = dir
	w.requests = 10240 - 500
	if _, err := w.candidate(&j, before, now, seen, r, 100, 400); err == nil {
		t.Fatal("protected reserve")
	}
	w.requests = 80
	if _, err := w.candidate(&j, before, nil, seen, r, 100, 400); err == nil {
		t.Fatal("retained content missing")
	}
	if digest(j.head) != w.history || j.reserve(r) == nil {
		t.Fatal("lost global hold")
	}
}
