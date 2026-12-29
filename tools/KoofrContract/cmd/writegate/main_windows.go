//go:build windows && writelab

// This dedicated process has fixed operations. There are no account,
// filesystem, URL, file-name, body or method arguments. No credentials are
// accepted from stdin, command line, environment or a read collector.
package main

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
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
	conditional bool
	dir         string
	validate    func() bool
	active      bool
	n, bytes    int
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
	// Initial discovery/provisioning has 128 slots. Only the independently
	// bound conditional trial has its own additional 128-slot tranche.
	limit := 128
	if m.conditional {
		limit += 128
	}
	if e != nil || len(entries)%2 != 0 || len(entries) >= 2*limit {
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
	if observationBuild {
		if cmd != observationVerb || os.Getenv("CI") != "" || os.Getenv("GITHUB_ACTIONS") != "" {
			return candidateDenied
		}
		return session("library24")
	}
	if sessionCommand(cmd) && os.Getenv("CI") == "" && os.Getenv("GITHUB_ACTIONS") == "" {
		if cmd == "stream24" {
			return streamLibrary24()
		}
		return session(cmd)
	}
	if (cmd != "inspect" && cmd != "provision" && cmd != "challenge" && cmd != "conditions" && cmd != "scheduled" && cmd != "history" && cmd != "marker" && cmd != "marker-review" && cmd != "observe-removal") || os.Getenv("CI") != "" || os.Getenv("GITHUB_ACTIONS") != "" {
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
	if e != nil || json.Unmarshal(raw, &bound) != nil || bound.Root != c.Root {
		return candidateDenied
	}
	// Require continuity with the completed first discovery, including the
	// budget. An existing or interrupted provisioning session is never replayed.
	slots, e := os.ReadDir(traffic)
	if e != nil || bound.Slots < 6 || bound.Slots > 32 {
		return candidateDenied
	}
	x := reservation.Initial{Directory: filepath.Join(dir, "initial"), Build: bound.Image, Binding: sha256.Sum256(raw), Candidate: c, Empty: bound.Empty}
	if cmd == "challenge" || cmd == "conditions" || cmd == "scheduled" || cmd == "history" || cmd == "marker" || cmd == "marker-review" || cmd == "observe-removal" {
		exe, err := os.Executable()
		if err != nil {
			return candidateDenied
		}
		previous, err := readLabFile(filepath.Join(filepath.Dir(exe), "prior.json"), 4096)
		if err != nil || sha256.Sum256(previous) != bound.Policy {
			return candidateDenied
		}
		current, err := readLabFile(filepath.Join(filepath.Dir(exe), "policy.json"), 4096)
		var prior, next enrollmentPolicy
		if err != nil || sha256.Sum256(current) != before.Policy || json.Unmarshal(previous, &prior) != nil || json.Unmarshal(current, &next) != nil ||
			prior.EmailHash != next.EmailHash || prior.UserHash != next.UserHash || prior.Mount != next.Mount || prior.Candidate != next.Candidate ||
			!prior.Approved || !next.Approved || len(slots) < 2*(bound.Slots+51) {
			return candidateDenied
		}
		if cmd == "marker" {
			if len(slots) != 2*(bound.Slots+179) || len(slots)/2+57 > 256 || create(filepath.Join(dir, "marker.once"), before.Image[:]) != nil {
				return candidateDenied
			}
			m.conditional = true
			r, err := x.Marker(ctx, before.Image)
			fmt.Printf("marker_reserved=%d independently_verified=%d file_bytes=%d\n", r.Reserved, r.Verified, r.Payload)
			return err
		}
		if cmd == "history" {
			if len(slots) != 2*(bound.Slots+165) || create(filepath.Join(dir, "history-v21.once"), before.Image[:]) != nil {
				return candidateDenied
			}
			m.conditional = true
			if err := x.VerifyHistory(ctx); err != nil {
				return err
			}
			fmt.Println("verified prior versions=2 content_bytes=18 unchanged_head=true")
			return nil
		}
		if cmd == "scheduled" {
			// Exact continuation of the reviewed refusal and the two condition
			// probes. No new store, resume, arbitrary body or generic IPC.
			info, err := os.Stdin.Stat()
			if err != nil || info.Mode()&os.ModeNamedPipe == 0 || len(slots) != 2*(bound.Slots+126) ||
				create(filepath.Join(dir, "scheduled.once"), before.Image[:]) != nil {
				return candidateDenied
			}
			m.conditional = true
			var token string
			r, err := x.Scheduled(ctx, before.Image, func(ctx context.Context, nonce reservation.Digest) ([]byte, error) {
				token = fmt.Sprintf("%x", nonce)
				fmt.Println("verified-b", token)
				return proposal(ctx, os.Stdin, token)
			})
			if err != nil || r.Reserved != 1 || r.Verified != 1 || r.Payload != 9 {
				return candidateDenied
			}
			fmt.Println("verified-c", token)
			return nil
		}
		if cmd == "conditions" || cmd == "marker-review" || cmd == "observe-removal" {
			audit := cmd == "observe-removal" && len(slots) == 2*(bound.Slots+229)
			status := 400
			offset := 51 + 12 + 25
			if cmd == "observe-removal" {
				offset = 224
				if audit {
					offset = 229
				}
				status = 200
			}
			if cmd == "marker-review" {
				offset = 208
			}
			input, err := readLabFile(filepath.Join(filepath.Dir(exe), "review.json"), 2048)
			var review struct {
				Head, Image, Program string
				Status               int
			}
			if err != nil || !exactFields(input, "Head", "Image", "Program", "Status") || json.Unmarshal(input, &review) != nil ||
				review.Status != status || review.Program != next.Build || len(slots) != 2*(bound.Slots+offset) {
				return candidateDenied
			}
			tip, ok := enrollmentHash(review.Head)
			image, valid := enrollmentHash(review.Image)
			if audit {
				cmd = "audit-removal"
			}
			if !ok || !valid || create(filepath.Join(dir, cmd+".once"), tip[:]) != nil {
				return candidateDenied
			}
			m.conditional = true
			if audit {
				if e := x.AuditRemoval(ctx, tip, image); e != nil {
					return e
				}
				fmt.Println("verified marker absence, retained metadata and scoped tombstone")
				return nil
			}
			if cmd == "observe-removal" {
				if e := x.ObserveRemoval(ctx, tip, image); e != nil {
					return e
				}
				fmt.Println("removed marker independently observed; no mutation dispatched")
				return nil
			}
			if cmd == "marker-review" {
				r, e := x.ReviewMarker(ctx, before.Image, reservation.Refusal{Head: tip, Image: image, Status: review.Status})
				fmt.Printf("final_marker_reserved=%d independent_receipts=%d\n", r.Reserved, r.Verified)
				return e
			}
			r, e := x.Conditions(ctx, before.Image, reservation.Refusal{Head: tip, Image: image, Status: review.Status})
			fmt.Printf("conditions_reserved=%d independent_receipts=%d charged_file_bytes=%d\n", r.Reserved, r.Verified, r.Payload)
			return e
		}
		if (len(slots)-2*(bound.Slots+51))%24 != 0 || len(slots) > 2*(bound.Slots+51+36) {
			return candidateDenied
		}
		// A read-only preflight may have consumed slots without reserving
		// a mutation. Never repeat the same build or an attempted send.
		if create(filepath.Join(dir, fmt.Sprintf("challenge-%x", before.Image)), []byte("reserved")) != nil {
			return candidateDenied
		}
		m.conditional = true
		r, err := x.Challenge(ctx, before.Image)
		fmt.Printf("challenge_reserved=%d independent_receipts=%d charged_file_bytes=%d\n", r.Reserved, r.Verified, r.Payload)
		return err
	}
	if bound.Image != before.Image || bound.Policy != before.Policy || len(slots) != 2*bound.Slots {
		return candidateDenied
	}
	r, e := x.Provision(ctx)
	fmt.Printf("reserved=%d independent_receipts=%d charged_file_bytes=%d\n", r.Reserved, r.Verified, r.Payload)
	return e
}

func proposal(ctx context.Context, in io.Reader, token string) ([]byte, error) {
	done := make(chan []byte, 1)
	go func() {
		b, e := io.ReadAll(io.LimitReader(in, 75))
		if e != nil || len(token) != 64 || string(b) != token+" fixture-c" {
			b = nil
		}
		done <- b
	}()
	select {
	case b := <-done:
		if len(b) != 74 {
			return nil, candidateDenied
		}
		return b[65:], nil
	case <-time.After(15 * time.Second):
		return nil, candidateDenied
	case <-ctx.Done():
		return nil, candidateDenied
	}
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
		if !observationBuild && !errors.Is(err, candidateDenied) {
			fmt.Println("stopped; reconcile before any further request", err.Error())
		} else {
			fmt.Println("stopped; reconcile before any further request")
		}
		os.Exit(1)
	}
}
