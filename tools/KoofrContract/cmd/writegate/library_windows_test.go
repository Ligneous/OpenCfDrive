//go:build windows && writelab

package main

import (
	"bytes"
	"os"
	"path/filepath"
	"testing"

	"example.org/koofrcontract/internal/reservation"
	probe "example.org/koofrcontract/internal/writeprobe"
)

func TestIndependentLibraryJournal(t *testing.T) {
	m := &meter22{dir: t.TempDir(), parent: digest("traffic"), valid: func() bool { return true }}
	if m.reserve(16384) != nil || m.record(1) != nil {
		t.Fatal("meter")
	}
	dir := t.TempDir()
	for _, d := range []string{"journal", "witness"} {
		if os.Mkdir(filepath.Join(dir, d), 0700) != nil {
			t.Fatal("dir")
		}
	}
	head := libraryEvent{Initialized: true, Changes: 19, Binding: digest("test"), Members: probe.Catalog{}, Budget: reservation.Budget{Headroom: 16 << 20}}
	open := func() *libraryJournal { return &libraryJournal{dir: dir, meter: m, head: head} }
	j := open()
	if j.mark("bound") != nil {
		t.Fatal("genesis")
	}
	req := probe.LibraryRequest{ID: "012345678901234567890123456789ab", Kind: "create", Path: "sample.bin", Data: []byte{255, 0, 12}}
	req.SHA256 = probe.Hash(req.Data)
	if j.reserve(req) != nil {
		t.Fatal("reserve")
	}
	for _, state := range []string{"reserved", "dispatch", "answered", "confirmed"} {
		if state != "reserved" && j.mark(state) != nil {
			t.Fatal(state)
		}
		j = open()
		if j.load() != nil || j.head.State != state || j.head.Budget.Uploaded != 3 || j.head.Changes != 20 || j.reserve(req) == nil {
			t.Fatal("replay", state)
		}
	}
	for _, bad := range []string{"../a", "/root", "Foo/../Bar", "%252f", "NUL.txt", "e\u0301", "a\\b", "test.", "file:x", "A//B", "x/?path=evil"} {
		if probe.SafeRelative(bad) {
			t.Fatal("accepted invalid path")
		}
	}
	if !probe.SafeRelative("Demo/Test-23/素材 1.bin") {
		t.Fatal("valid path")
	}
	for _, bad := range []string{`{"Kind":"list","url":"other"}`, `{"Kind":"list","Kind":"get"}`} {
		if _, e := readLibraryRequest(bytes.NewBufferString(bad)); e == nil {
			t.Fatal("bad input")
		}
	}
	if os.Rename(filepath.Join(dir, "journal", "0005.bin"), filepath.Join(dir, "missing")) != nil || open().load() == nil {
		t.Fatal("one-sided rollback")
	}
}
