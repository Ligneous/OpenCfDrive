//go:build windows && writelab

// This dedicated process has two fixed operations. There are no account,
// filesystem, URL, file-name, body or method arguments. No credentials are
// accepted from stdin, command line, environment or a read collector.
package main

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"runtime/debug"
	"strconv"
	"time"

	"example.org/koofrcontract/internal/reservation"
	"example.org/koofrcontract/internal/writeprobe"
)

func create(name string, data []byte) error {
	f, e := os.OpenFile(name, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if e != nil {
		return candidateDenied
	}
	_, e = f.Write(data)
	if e == nil {
		e = f.Sync()
	}
	if f.Close() != nil || e != nil {
		return candidateDenied
	}
	return nil
}

type tally struct {
	dir      string
	validate func() bool
	active   bool
	n, bytes int
}

// Every outbound request consumes a fixed 16 KiB response slot even on
// interruption. Never allocate a fresh budget on restart. A missing receipt
// or a gap in the contiguous sequence requires review.
func (m *tally) reserve(max int64) error {
	if m.active || max <= 0 || max > 16384 || !m.validate() {
		return candidateDenied
	}
	dir, e := os.Lstat(m.dir)
	if e != nil || !dir.IsDir() || dir.Mode()&os.ModeSymlink != 0 {
		return candidateDenied
	}
	entries, e := os.ReadDir(m.dir)
	if e != nil || len(entries)%2 != 0 || len(entries) >= 256 {
		return candidateDenied
	}
	for i, entry := range entries {
		suffix := "hold"
		if i%2 == 1 {
			suffix = "used"
		}
		if !entry.Type().IsRegular() || entry.Name() != fmt.Sprintf("%03d.%s", i/2, suffix) {
			return candidateDenied
		}
		raw, err := readLabFile(filepath.Join(m.dir, entry.Name()), 5)
		n, parse := strconv.Atoi(string(raw))
		if err != nil || parse != nil || n < 0 || n > 16384 || i%2 == 0 && n != 16384 {
			return candidateDenied
		}
	}
	m.n = len(entries) / 2
	if create(filepath.Join(m.dir, fmt.Sprintf("%03d.hold", m.n)), []byte("16384")) != nil {
		return candidateDenied
	}
	m.active = true
	return nil
}

func (m *tally) record(size int64) error {
	if !m.active || size < 0 || size > 16384 {
		return candidateDenied
	}
	if create(filepath.Join(m.dir, fmt.Sprintf("%03d.used", m.n)), []byte(fmt.Sprint(size))) != nil {
		return candidateDenied
	}
	m.bytes += int(size)
	m.n++
	m.active = false
	return nil
}

type pin struct {
	Image, Policy [32]byte
	Root          string
	Empty         writeprobe.Evidence
	Slots         int
}

func readPins() (pin, error) {
	exe, e := os.Executable()
	if e != nil {
		return pin{}, candidateDenied
	}
	file, e := readLabFile(exe, 128<<20)
	if e != nil {
		return pin{}, candidateDenied
	}
	p, e := readLabFile(filepath.Join(filepath.Dir(exe), "policy.json"), 4096)
	if e != nil {
		return pin{}, candidateDenied
	}
	return pin{Image: sha256.Sum256(file), Policy: sha256.Sum256(p)}, nil
}

func run(cmd string) error {
	if (cmd != "inspect" && cmd != "provision") || os.Getenv("CI") != "" || os.Getenv("GITHUB_ACTIONS") != "" {
		return candidateDenied
	}
	before, e := readPins()
	if e != nil {
		return candidateDenied
	}
	c, dir, e := loadCandidate()
	if e != nil {
		return candidateDenied
	}
	validate := func() bool {
		v, d, e := loadCandidate()
		again, err := readPins()
		return e == nil && err == nil && before == again && d == dir && v.Email == c.Email && v.Password == c.Password && v.Root == c.Root && v.ProtectedMount == c.ProtectedMount && v.ProtectedAccount == c.ProtectedAccount
	}
	if !validate() {
		return candidateDenied
	}
	traffic := filepath.Join(dir, "response-slots")
	receipt := filepath.Join(dir, "scope.dpapi")
	if cmd == "inspect" {
		// Only a different reviewed build may repeat an incomplete
		// read-only discovery. Never restart after binding or dispatch.
		for _, name := range []string{receipt, filepath.Join(dir, "initial")} {
			if _, err := os.Lstat(name); !os.IsNotExist(err) {
				return candidateDenied
			}
		}
		if err := os.Mkdir(traffic, 0700); err != nil && !os.IsExist(err) {
			return candidateDenied
		}
		if create(filepath.Join(dir, fmt.Sprintf("discovery-%x", before.Image)), []byte("reserved")) != nil {
			return candidateDenied
		}
	}
	m := tally{dir: traffic, validate: validate}
	c.Reserve = m.reserve
	c.Record = m.record
	defer func() {
		fmt.Printf("response_slots=%d received_bytes=%d incomplete=%t\n", m.n+boolInt(m.active), m.bytes, m.active)
	}()
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Minute)
	defer cancel()
	grant := before
	grant.Root = c.Root
	if cmd == "inspect" {
		evidence, e := writeprobe.Discover(ctx, c)
		if e != nil {
			return e
		}
		grant.Empty = evidence
		grant.Slots = m.n
		raw, _ := json.Marshal(grant)
		cipher, e := seal(raw)
		if e != nil || !validate() || create(receipt, cipher) != nil {
			return candidateDenied
		}
		fmt.Println("dedicated account, sole mount and empty inventory checked; no mutation")
		return nil
	}
	cipher, e := readLabFile(receipt, 16384)
	if e != nil {
		return candidateDenied
	}
	raw, e := unseal(cipher)
	var bound pin
	if e != nil || json.Unmarshal(raw, &bound) != nil || bound.Image != before.Image || bound.Policy != before.Policy || bound.Root != c.Root {
		return candidateDenied
	}
	// Require continuity with the completed first discovery, including the
	// budget. An existing or interrupted provisioning session is never replayed.
	slots, e := os.ReadDir(traffic)
	if e != nil || bound.Slots < 6 || bound.Slots > 32 || len(slots) != 2*bound.Slots {
		return candidateDenied
	}
	x := reservation.Initial{Directory: filepath.Join(dir, "initial"), Build: bound.Image, Binding: sha256.Sum256(raw), Candidate: c, Empty: bound.Empty}
	r, e := x.Provision(ctx)
	fmt.Printf("reserved=%d independent_receipts=%d charged_file_bytes=%d\n", r.Reserved, r.Verified, r.Payload)
	return e
}

func boolInt(b bool) int {
	if b {
		return 1
	}
	return 0
}

func main() {
	debug.SetTraceback("none")
	defer func() {
		if recover() != nil {
			fmt.Println("stopped; reconcile")
			os.Exit(1)
		}
	}()
	if len(os.Args) != 2 {
		fmt.Println("locked")
		os.Exit(2)
	}
	if err := run(os.Args[1]); err != nil {
		// Only the observer's closed diagnostic vocabulary may be printed.
		if !errors.Is(err, candidateDenied) {
			fmt.Println("stopped; reconcile before any further request", err.Error())
		} else {
			fmt.Println("stopped; reconcile before any further request")
		}
		os.Exit(1)
	}
}
