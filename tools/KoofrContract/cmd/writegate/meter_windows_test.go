//go:build windows && writelab

package main

import (
	"os"
	"path/filepath"
	"sync"
	"sync/atomic"
	"testing"
)

func TestHoldContinuity(t *testing.T) {
	dir := t.TempDir()
	enabled := true
	open := func() *tally { return &tally{dir: dir, validate: func() bool { return enabled }} }
	m := open()
	if m.reserve(16385) == nil || m.reserve(9) != nil || open().reserve(9) == nil || m.record(16385) == nil || m.record(9) != nil {
		t.Fatal("hold")
	}
	enabled = false
	if open().reserve(10) == nil {
		t.Fatal("revoked")
	}
	enabled = true
	if os.WriteFile(filepath.Join(dir, "000.used"), []byte("x"), 0600) != nil || open().reserve(10) == nil {
		t.Fatal("damage")
	}
}
func TestConcurrentHold(t *testing.T) {
	dir := t.TempDir()
	var n atomic.Int32
	var w sync.WaitGroup
	for i := 0; i < 8; i++ {
		w.Add(1)
		go func() {
			defer w.Done()
			m := tally{dir: dir, validate: func() bool { return true }}
			if m.reserve(10) == nil {
				n.Add(1)
			}
		}()
	}
	w.Wait()
	if n.Load() != 1 {
		t.Fatal("double reservation")
	}
}
