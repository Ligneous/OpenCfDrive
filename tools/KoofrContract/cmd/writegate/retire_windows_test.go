//go:build windows && writelab

package main

import (
	probe "example.org/koofrcontract/internal/writeprobe"
	"strings"
	"testing"
)

func TestNewObjectRequired(t *testing.T) {
	id := func(b string) string { return strings.Repeat(b, 32) }
	v := probe.Member{Path: "some/file.md", Size: 12, Modified: 3, MD5: id("1"), SHA256: id("a") + id("b")}
	old := v
	old.SHA256 = id("a") + id("c")
	old.MD5 = id("2")
	a := disposalPermit{id("1"), id("2"), id("3"), id("4"), old, v}
	j := libraryJournal{used: map[string]bool{a.Create: true, a.Replace: true}, head: libraryEvent{State: "confirmed", Members: probe.Catalog{v.Path: v}, Intent: probe.LibraryRequest{Kind: "replace", ID: a.Replace, Path: v.Path, Prior: &old, SHA256: v.SHA256}}}
	request := probe.LibraryRequest{Kind: "challenge-remove", Path: v.Path, Prior: &v, ID: a.Challenge}
	if j.disposalAllowed(a, request) || request.Validate(j.head.Members, true) {
		t.Fatal("legacy object")
	}
	j.fresh = map[string]probe.Member{a.Create: old}
	if !j.disposalAllowed(a, request) {
		t.Fatal("challenge")
	}
	j.used[a.Challenge] = true
	if j.disposalAllowed(a, request) {
		t.Fatal("replay")
	}
	request.ID, request.Kind = a.Remove, "remove"
	if j.disposalAllowed(a, request) || request.Validate(j.head.Members, true) {
		t.Fatal("direct")
	}
	j.head.Intent = probe.LibraryRequest{Kind: "challenge-remove", ID: a.Challenge}
	j.head.Disposal = &disposal{Permit: a, Status: 412}
	j.head.State = "answered"
	if j.disposalAllowed(a, request) {
		t.Fatal("unverified answer")
	}
	j.head.State = "refused"
	if !j.disposalAllowed(a, request) {
		t.Fatal("refusal")
	}
	j.head.Members[v.Path] = old
	if j.disposalAllowed(a, request) {
		t.Fatal("race")
	}
}
