//go:build windows && writelab

package main

import (
	"os"
	"path/filepath"
	"testing"
)

func TestBoundedRenewal(t *testing.T) {
	root := t.TempDir()
	initial := digest("session")
	fresh := func() *meter22 { return &meter22{parent: initial, dir: root, valid: func() bool { return true }} }
	orig := fresh()
	if orig.reserve(16384) != nil || orig.record(100) != nil {
		t.Fatal("initial")
	}
	a := allowance24{Count: 1, Traffic: orig.parent, Total: 100}
	locks := prefixLocks{dirs: map[string]*os.File{}, tip: prefixTip{origin: initial}}
	defer locks.close()
	load := func() *meter22 { m := fresh(); m.extension = &a; m.locks = &locks; return m }
	m := load()
	if m.load() != nil || m.count != 1 || m.total != 100 || m.maxTotal() != 100+(256<<20) || m.maxRequests() != 6144 || m.maxChanges() != 200 || m.maxContent() != 128<<20 {
		t.Fatal("lost initial counters")
	}
	if os.WriteFile(filepath.Join(root, "0001.json"), []byte("modified"), 0600) == nil {
		t.Fatal("mutable checkpoint")
	}
	if m.reserve(32<<20+1) != nil || m.record(123) != nil {
		t.Fatal("append")
	}
	next := load()
	if next.load() != nil || next.content != 123 || next.total != 223 || next.count != 2 || len(locks.files) == 0 {
		t.Fatal("increment")
	}
	a.Total++
	if load().load() == nil {
		t.Fatal("different extension")
	}
	a.Total--
	locks.close()
	if os.WriteFile(filepath.Join(root, "0001.json"), []byte("modified"), 0600) != nil {
		t.Fatal("leaked lock")
	}
	cold := fresh()
	cold.extension = &a
	if cold.load() == nil {
		t.Fatal("cold mutation")
	}
	next.count = 6144
	if next.fits(1) {
		t.Fatal("request overrun")
	}
	next.count = 2
	next.content = 128 << 20
	if next.fits(1) {
		t.Fatal("body overrun")
	}
	next.total = next.maxTotal() - 1
	if next.fits(16384) {
		t.Fatal("response overrun")
	}
}
