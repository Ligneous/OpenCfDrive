//go:build windows && writelab

package main

import "testing"

func TestAppendedResponseBudget(t *testing.T) {
	root := t.TempDir()
	allowed := true
	fresh := func() *meter22 {
		return &meter22{dir: root, parent: digest("bound"), valid: func() bool { return allowed }}
	}
	m := fresh()
	if m.reserve(65537) != nil || m.reserve(1) == nil || fresh().load() == nil {
		t.Fatal("unsettled slot")
	}
	if m.record(65536) != nil || m.reserve(16384) != nil || m.record(99) != nil {
		t.Fatal("charge")
	}
	m = fresh()
	if m.load() != nil || m.count != 2 || m.total != 65635 || m.content != 65536 {
		t.Fatal("lost usage")
	}
	m.count = 2048
	if m.fits(1) {
		t.Fatal("count")
	}
	m.count = 2
	m.content = 32 << 20
	if m.fits(1) {
		t.Fatal("bytes")
	}
	m.total = 64 << 20
	if m.fits(16384) {
		t.Fatal("body")
	}
	allowed = false
	if fresh().reserve(10) == nil || sessionCommand("upload") || sessionCommand("../observe22") {
		t.Fatal("scope")
	}
}
