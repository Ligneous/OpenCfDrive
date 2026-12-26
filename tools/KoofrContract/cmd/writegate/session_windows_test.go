//go:build windows && writelab

package main

import (
	"errors"
	"testing"

	"example.org/koofrcontract/internal/reservation"
)

func TestUnobservedReadRequiresTerminalReceipt(t *testing.T) {
	dir := t.TempDir()
	slots := t.TempDir()
	fresh := func() *meter22 {
		return &meter22{dir: slots, parent: digest("bound"), valid: func() bool { return true }}
	}
	check := func(m *meter22, final bool) error {
		return m.chargeMissingRead(dir, pin{Image: digest("gate"), Policy: digest("policy")}, digest("reviewer"), func() (reservation.Digest, error) {
			if !final {
				return reservation.Digest{}, errors.New("not terminal")
			}
			return digest("complete"), nil
		})
	}
	m := fresh()
	for _, size := range []int64{16384, 65537} {
		if m.reserve(size) != nil || fresh().load() == nil {
			t.Fatal("lost interruption")
		}
		m = fresh()
		if m.scan(true) != nil || check(m, false) == nil || fresh().load() == nil {
			t.Fatal("unsafe settlement")
		}
		if check(m, true) != nil || check(m, true) == nil {
			t.Fatal("one charge required")
		}
		m = fresh()
		if m.load() != nil {
			t.Fatal("reopen")
		}
	}
	if m.total != 81921 || m.content != 65537 || m.count != 2 || m.pending != 0 {
		t.Fatal("incorrect cost")
	}
}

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
