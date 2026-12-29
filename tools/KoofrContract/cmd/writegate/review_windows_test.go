//go:build windows && writelab

package main

import (
	probe "example.org/koofrcontract/internal/writeprobe"
	"os"
	"os/exec"
	"strings"
	"sync"
	"testing"
)

func TestReviewAcrossProcesses(t *testing.T) {
	id := func(n string) string { return strings.Repeat(n, 32) }
	first, current := []byte("earlier"), []byte("later")
	member := func(b []byte) probe.Member {
		m := (probe.LibraryRequest{Path: "held.md", Data: b}).Target()
		m.Modified = 123
		return m
	}
	a := disposalPermit{id("1"), id("2"), id("3"), id("4"), member(first), member(current)}
	j := libraryJournal{used: map[string]bool{a.Create: true, a.Replace: true, a.Challenge: true}, fresh: map[string]probe.Member{a.Create: a.First},
		head: libraryEvent{Initialized: true, Index: 7, Requests: 30, Changes: 3, Traffic: digest("traffic"), Binding: digest("binding"), State: "challenge-held",
			Members: probe.Catalog{a.Current.Path: a.Current}, Restricted: []string{a.Current.Path}, Disposal: &disposal{Permit: a, Sent: 1},
			Intent: probe.LibraryRequest{Kind: "challenge-remove", Path: a.Current.Path, ID: a.Challenge, Prior: &a.Current}}}
	h := digest(j.head)
	r := probe.LibraryRequest{ID: id("5"), Kind: "create", Path: "separate.txt", Data: []byte("new"), SHA256: probe.Hash([]byte("new"))}
	observed := probe.Catalog{a.Current.Path: a.Current}
	v, err := j.reviewSeparateCreate(h, first, current, observed, r)
	if err != nil || j.reserve(r) == nil {
		t.Fatal("expected review only")
	}
	if dir := os.Getenv("OCFD_REVIEW_CHILD"); dir != "" {
		if v.retain(dir) != nil {
			os.Exit(17)
		}
		return
	}
	dir := t.TempDir()
	var wg sync.WaitGroup
	results := make(chan int, 2)
	for i := 0; i < 2; i++ {
		wg.Add(1)
		go func() {
			defer wg.Done()
			cmd := exec.Command(os.Args[0], "-test.run=^TestReviewAcrossProcesses$")
			cmd.Env = append(os.Environ(), "OCFD_REVIEW_CHILD="+dir)
			if err := cmd.Run(); err == nil {
				results <- 0
			} else if exit, ok := err.(*exec.ExitError); ok {
				results <- exit.ExitCode()
			} else {
				results <- 100
			}
		}()
	}
	wg.Wait()
	x, y := <-results, <-results
	if !(x == 17 && y == 0 || x == 0 && y == 17) || v.retain(dir) == nil {
		t.Fatal("repeat review", x, y)
	}
	refuse := func() {
		t.Helper()
		if _, err := j.reviewSeparateCreate(h, first, current, observed, r); err == nil {
			t.Fatal("bad proposal")
		}
	}
	r.Path = "HELD.md"
	refuse()
	r.Path = "separate.txt"
	r.ID = a.Remove
	refuse()
	r.ID = id("5")
	first[0] ^= 1
	refuse()
	first[0] ^= 1
	observed[a.Current.Path] = a.First
	refuse()
	observed[a.Current.Path] = a.Current
	j.head.Index--
	refuse()
	j.head.Index++
	if digest(j.head) != h || j.reserve(r) == nil {
		t.Fatal("hold lost")
	}
}
