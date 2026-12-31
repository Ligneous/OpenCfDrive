//go:build windows && writelab

package main

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"sort"
	"strconv"
	"syscall"
	"time"

	"example.org/koofrcontract/internal/reservation"
	"example.org/koofrcontract/internal/writeprobe"
)

// Separate response grants leave the first 256 slot pairs untouched.
type allowance struct {
	Image, Policy, Enrollment, Past                                              [32]byte
	PreviousRequests, PreviousBytes, PreviousMutations, Requests, Content, Total int
}
type usage struct {
	Previous        [32]byte
	Limit, Received int
}
type meter22 struct {
	observationUntil      int64
	extension             *allowance24
	increment             *increment26
	locks                 *prefixLocks
	dir                   string
	valid                 func() bool
	parent                [32]byte
	count, content, total int
	pending               int
}

func digest(v any) [32]byte { b, _ := json.Marshal(v); return sha256.Sum256(b) }
func (m *meter22) load() error {
	return m.scan(false)
}
func (m *meter22) scan(allowInterrupted bool) error {
	files, err := os.ReadDir(m.dir)
	if err != nil || !allowInterrupted && len(files)%2 != 0 || len(files) > 2*m.maxRequests() {
		return candidateDenied
	}
	// Five-digit slots sort before some older four-digit slots.
	if len(files) > 10000 {
		sort.Slice(files, func(i, k int) bool {
			a, b := files[i].Name(), files[k].Name()
			return len(a) < len(b) || len(a) == len(b) && a < b
		})
	}
	start := 0
	if m.locks != nil && m.locks.ready {
		saved := m.locks.tip
		if saved.policy != m.limitsDigest() || saved.origin != m.parent || len(files) < saved.count*2 || saved.dir != m.dir {
			return candidateDenied
		}
		m.parent, m.count, m.content, m.total = saved.parent, saved.count, saved.content, saved.total
		start = saved.count * 2
	}
	for i, f := range files {
		if !f.Type().IsRegular() || f.Name() != fmt.Sprintf("%04d.json", i) {
			return candidateDenied
		}
		if i < start {
			continue
		}
		raw, e := openChecked(filepath.Join(m.dir, f.Name()), 512, m.locks)
		var row usage
		if e != nil || json.Unmarshal(raw, &row) != nil || digest(row) != sha256.Sum256(raw) || row.Previous != m.parent {
			return candidateDenied
		}
		if i%2 == 0 {
			if row.Received != -1 || !m.fits(row.Limit) {
				return candidateDenied
			}
			m.pending = row.Limit
		} else {
			charge := row.Received
			if charge == -2 {
				charge = row.Limit
			}
			if row.Limit != m.pending || !m.consume(charge) {
				return candidateDenied
			}
		}
		m.parent = digest(row)
		if a := m.increment; a != nil && i+1 == a.Count*2 && (m.parent != a.Traffic || m.content != a.Content || m.total != a.Total) {
			return candidateDenied
		}
		if m.extension != nil && i+1 == m.extension.Count*2 && (m.parent != m.extension.Traffic || m.total != m.extension.Total || m.content != m.extension.Content) {
			return candidateDenied
		}
	}
	if m.increment != nil && m.count < m.increment.Count {
		return candidateDenied
	}
	if m.extension != nil && m.count < m.extension.Count {
		return candidateDenied
	}
	if m.locks != nil {
		m.locks.commit(m)
	}
	return nil
}
func (m *meter22) fits(n int) bool {
	return n >= 1 && n <= m.maxFile()+1 && m.count < m.maxRequests() && m.total+n <= m.maxTotal() && (n == 16384 || m.content+n <= m.maxContent())
}
func (m *meter22) consume(n int) bool {
	if m.pending <= 0 || n < 0 || n > m.pending {
		return false
	}
	if m.pending != 16384 {
		m.content += n
	}
	m.total += n
	m.count++
	m.pending = 0
	return true
}
func (m *meter22) append(n int) error {
	offset := 2 * m.count
	if n >= 0 || n == -2 {
		offset++
	}
	row := usage{m.parent, m.pending, n}
	raw, _ := json.Marshal(row)
	if create(filepath.Join(m.dir, fmt.Sprintf("%04d.json", offset)), raw) != nil {
		return candidateDenied
	}
	m.parent = digest(row)
	return nil
}
func (m *meter22) reserve(limit int64) error {
	if m.pending != 0 || !m.fits(int(limit)) || !m.valid() {
		return candidateDenied
	}
	m.pending = int(limit)
	return m.append(-1)
}
func (m *meter22) record(n int64) error {
	if m.pending == 0 || n < 0 || int(n) > m.pending || m.append(int(n)) != nil || !m.consume(int(n)) {
		return candidateDenied
	}
	return nil
}

var commands = map[string][2]int{
	"retire27": {0, -1},
	"extend26": {0, -1}, "bind24": {0, -1}, "library24": {0, -1}, "stream24": {0, -1}, "bind23": {0, -1}, "library23": {0, -1},
	"charge-read22": {0, -1},
	"review22":      {0, -1}, "reconcile22": {0, -1},
	"extend22": {0, -1}, "observe22": {0, -1}, "prepare22": {1, -1}, "seed22": {2, -1}, "empty22": {3, -1}, "accent22": {4, -1},
	"create22": {5, -1}, "save22": {6, -1}, "arrival22": {7, -1}, "revision22": {8, -1}, "conflict22": {9, -1},
	"read-original22": {0, 0}, "read-accent22": {0, 2}, "read-note22": {0, 3}, "read-arrival22": {0, 4},
}

func sessionCommand(cmd string) bool { _, ok := commands[cmd]; return ok }
func session(cmd string) error {
	op, ok := commands[cmd]
	if !ok {
		return candidateDenied
	}
	image, e := readPins()
	if e != nil {
		return candidateDenied
	}
	offline := cmd == "charge-read22"
	extended := cmd == "extend26" || cmd == "bind24" || cmd == "library24" || cmd == "stream24" || cmd == "retire27"
	library := extended || cmd == "bind23" || cmd == "library23"
	dir, e := candidateDirectory()
	if e != nil {
		return candidateDenied
	}
	original := filepath.Join(dir, "scope.dpapi")
	cipher, e := readLabFile(original, 16384)
	if e != nil {
		return candidateDenied
	}
	raw, e := unseal(cipher)
	var old pin
	if e != nil || json.Unmarshal(raw, &old) != nil || old.Slots < 6 || old.Slots > 32 {
		return candidateDenied
	}
	exe, e := os.Executable()
	if e != nil {
		return candidateDenied
	}
	reviewer := image.Image
	var c writeprobe.Config
	if offline {
		// This maintenance binary does not open the app password. Check
		// the enrolled sibling's digest against the sealed amendment below.
		binary, err := readLabFile(filepath.Join(filepath.Dir(exe), "gate.exe"), 128<<20)
		if err != nil {
			return candidateDenied
		}
		image.Image = sha256.Sum256(binary)
		c.Root = old.Root
	} else {
		hours := int64(24)
		if library {
			hours = 72
			if extended {
				hours = 168
			}
		}
		loaded, err := scopedCandidate(exe, dir, time.Now().Unix(), hours)
		if err != nil || old.Root != loaded.Root {
			return candidateDenied
		}
		c = loaded
	}
	prior, e := readLabFile(filepath.Join(filepath.Dir(exe), "prior.json"), 4096)
	active, f := readLabFile(filepath.Join(filepath.Dir(exe), "policy.json"), 4096)
	var a, b enrollmentPolicy
	if e != nil || f != nil || sha256.Sum256(prior) != old.Policy || sha256.Sum256(active) != image.Policy || json.Unmarshal(prior, &a) != nil || json.Unmarshal(active, &b) != nil || a.Candidate != b.Candidate || a.UserHash != b.UserHash || a.EmailHash != b.EmailHash || a.Mount != b.Mount || !a.Approved || !b.Approved {
		return candidateDenied
	}
	ptr, e := syscall.UTF16PtrFromString(original)
	if e != nil {
		return candidateDenied
	}
	// Serialize the new request plan without opening the credential for writing.
	lock, e := syscall.CreateFile(ptr, syscall.GENERIC_READ, 0, nil, syscall.OPEN_EXISTING, syscall.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if e != nil {
		return candidateDenied
	}
	defer syscall.CloseHandle(lock)
	previous := filepath.Join(dir, "response-slots")
	entries, e := os.ReadDir(previous)
	if e != nil || len(entries) != 512 {
		return candidateDenied
	}
	grant := allowance{Image: image.Image, Policy: image.Policy, Enrollment: sha256.Sum256(raw), PreviousRequests: 256, PreviousMutations: 10, Requests: 2048, Content: 32 << 20, Total: 64 << 20}
	for i, entry := range entries {
		suffix := "hold"
		if i%2 != 0 {
			suffix = "used"
		}
		if !entry.Type().IsRegular() || entry.Name() != fmt.Sprintf("%03d.%s", i/2, suffix) {
			return candidateDenied
		}
		text, e := readLabFile(filepath.Join(previous, entry.Name()), 5)
		n, f := strconv.Atoi(string(text))
		if e != nil || f != nil || n < 0 || n > 16384 || i%2 == 0 && n != 16384 {
			return candidateDenied
		}
		if i%2 != 0 {
			grant.PreviousBytes += n
		}
		grant.Past = digest(struct {
			Previous [32]byte
			Value    int
		}{grant.Past, n})
	}
	if grant.PreviousBytes <= 0 {
		return candidateDenied
	}
	addition := filepath.Join(dir, "extension22.dpapi")
	slots := filepath.Join(dir, "slots22")
	meter := meter22{dir: slots, parent: digest(grant), valid: func() bool {
		next, e := readPins()
		hours := int64(24)
		if library {
			hours = 72
			if extended {
				hours = 168
			}
		}
		check, err := scopedCandidate(exe, dir, time.Now().Unix(), hours)
		return e == nil && next == image && b.Expires > time.Now().Unix() && err == nil && check.Email == c.Email && check.Root == c.Root && check.Password == c.Password
	}}
	c.Reserve = meter.reserve
	c.Record = meter.record
	runner := reservation.Extension{Initial: reservation.Initial{Directory: filepath.Join(dir, "initial"), Build: old.Image, Binding: grant.Enrollment, Candidate: c, Empty: old.Empty}, Image: image.Image, Policy: image.Policy, Traffic: meter.parent}
	if !observationBuild && cmd == "extend22" {
		v, _ := json.Marshal(grant)
		sealed, e := seal(v)
		if e != nil || create(addition, sealed) != nil || os.Mkdir(slots, 0700) != nil || runner.Initialize() != nil {
			return candidateDenied
		}
		fmt.Println("extension-bound")
		return nil
	}
	sealed, e := readLabFile(addition, 16384)
	if e != nil {
		return candidateDenied
	}
	v, e := unseal(sealed)
	var first allowance
	if e != nil || json.Unmarshal(v, &first) != nil {
		return candidateDenied
	}
	grant.Policy, grant.Image = first.Policy, first.Image
	if sha256.Sum256(v) != digest(grant) {
		return candidateDenied
	}
	meter.parent = digest(grant)
	runner.Image, runner.Policy, runner.Traffic = grant.Image, grant.Policy, meter.parent
	runner.Current = image.Image
	if extended {
		if cmd == "stream24" {
			meter.locks = &active24.locks
		}
		if e = loadAllowance24(dir, &meter, cmd, grant, image, b); e != nil {
			return e
		}
	}
	if extended {
		if e = meter.loadIncrement(dir, cmd); e != nil {
			return e
		}
	}
	if e = meter.scan(cmd == "review22" || offline); e != nil {
		return candidateDenied
	}
	parent := image
	if library {
		buf, err := readLabFile(filepath.Join(filepath.Dir(exe), "parent.json"), 4096)
		var policy enrollmentPolicy
		if err != nil || json.Unmarshal(buf, &policy) != nil || policy.Candidate != b.Candidate || policy.UserHash != b.UserHash || policy.EmailHash != b.EmailHash || policy.Mount != b.Mount || !policy.Approved {
			return candidateDenied
		}
		d, ok := enrollmentHash(policy.Build)
		if !ok {
			return candidateDenied
		}
		parent.Image = d
		parent.Policy = sha256.Sum256(buf)
	}
	if parent.Image != first.Image || parent.Policy != first.Policy {
		// Append a reviewed replacement build to the original scope. Bind the
		// exact interrupted tip in both journals and charge the entire lost
		// response allowance. This action performs no network operation.
		link := filepath.Join(dir, fmt.Sprintf("review22-%x.dpapi", parent.Image))
		type amendment struct {
			Grant, Image, Policy, Hold, Usage [32]byte
			Count                             int
		}
		if !observationBuild && cmd == "review22" {
			head, err := runner.PendingHead()
			if err != nil || meter.pending != 16384 {
				return candidateDenied
			}
			review := amendment{digest(grant), image.Image, image.Policy, head, meter.parent, meter.count}
			src, _ := json.Marshal(review)
			locked, err := seal(src)
			if err != nil || create(link, locked) != nil || meter.append(-2) != nil {
				return candidateDenied
			}
			fmt.Println("extension-bound")
			return nil
		}
		locked, err := readLabFile(link, 4096)
		if err != nil {
			return candidateDenied
		}
		src, err := unseal(locked)
		var review amendment
		if err != nil || json.Unmarshal(src, &review) != nil || review.Grant != digest(grant) || review.Image != parent.Image || review.Policy != parent.Policy || review.Count < 0 || review.Count >= meter.count {
			return candidateDenied
		}
		originalHold, err := readLabFile(filepath.Join(slots, fmt.Sprintf("%04d.json", 2*review.Count)), 512)
		if err != nil || sha256.Sum256(originalHold) != review.Usage {
			return candidateDenied
		}
		runner.Review = review.Hold
	}
	if observationBuild {
		return observeOnly(dir, image, parent, runner, &meter)
	}
	if offline {
		return meter.chargeMissingRead(dir, image, reviewer, runner.TerminalReceipt)
	}
	if library {
		return serveLibrary(cmd, dir, image, parent, runner, &meter)
	}
	if cmd == "review22" || meter.pending != 0 || meter.count+44 > 2048 || meter.total+900000 > 64<<20 || meter.content+100000 > 32<<20 {
		return candidateDenied
	}
	ctx, cancel := context.WithTimeout(context.Background(), 150*time.Second)
	defer cancel()
	var report reservation.Report
	if cmd == "reconcile22" {
		report, e = runner.Reconcile(ctx)
	} else {
		report, e = runner.Run(ctx, op[0], op[1])
	}
	if e != nil {
		if regexp.MustCompile(`^[a-z0-9-]{1,56}$`).MatchString(e.Error()) {
			return e
		}
		return candidateDenied
	}
	// No account values, path or diagnostic response text cross the pipe.
	return json.NewEncoder(os.Stdout).Encode(report)
}

// Append a full charge, never a fabricated receipt. No request is made and
// no write is settled. A new observation must start with identity checks.
func (m *meter22) chargeMissingRead(dir string, gate pin, reviewer [32]byte, terminal func() (reservation.Digest, error)) error {
	if m.pending == 0 || m.parent == [32]byte{} || !m.fits(m.pending) {
		return candidateDenied
	}
	tip, err := terminal()
	if err != nil || tip == (reservation.Digest{}) {
		return candidateDenied
	}
	note := struct {
		Gate, Policy, Reviewer, Hold [32]byte
		Terminal                     reservation.Digest
		Index, Maximum               int
	}{gate.Image, gate.Policy, reviewer, m.parent, tip, m.count, m.pending}
	plain, err := json.Marshal(note)
	if err != nil {
		return candidateDenied
	}
	file := filepath.Join(dir, fmt.Sprintf("missing-read22-%04d.dpapi", m.count))
	if prior, err := readLabFile(file, 4096); err == nil {
		raw, err := unseal(prior)
		if err != nil || sha256.Sum256(raw) != sha256.Sum256(plain) {
			return candidateDenied
		}
	} else {
		raw, err := seal(plain)
		if err != nil || create(file, raw) != nil {
			return candidateDenied
		}
	}
	if m.append(-2) != nil || !m.consume(m.pending) {
		return candidateDenied
	}
	fmt.Println("unobserved-read-charged")
	return nil
}
