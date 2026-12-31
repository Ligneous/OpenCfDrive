//go:build windows && writelab

package main

import (
	"bufio"
	"bytes"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// Keep the original meter and its hash chain. The only new spending window
// starts at the once-sealed cursor, independently of subsequent build renewals.
type allowance24 struct {
	Origin, Traffic, Journal     [32]byte
	Count, Total, Content, Index int
	Until                        int64
}
type prefixTip struct {
	policy                [32]byte
	origin, parent        [32]byte
	count, content, total int
	dir                   string
}
type prefixLocks struct {
	dirs  map[string]*os.File
	files []*os.File
	tip   prefixTip
	ready bool
}

func (l *prefixLocks) commit(m *meter22) {
	l.tip = prefixTip{m.limitsDigest(), l.tip.origin, m.parent, m.count, m.content, m.total, m.dir}
	l.ready = true
}
func (l *prefixLocks) close() {
	for i := len(l.files) - 1; i >= 0; i-- {
		l.files[i].Close()
	}
	*l = prefixLocks{}
}

func (m *meter22) maxRequests() int {
	if m.extension != nil {
		if m.increment != nil {
			return 10240
		}
		return 6144
	}
	return 2048
}
func (m *meter22) maxTotal() int {
	if m.extension != nil {
		if m.increment != nil {
			return m.extension.Total + (512 << 20)
		}
		return m.extension.Total + (256 << 20)
	}
	return 64 << 20
}
func (m *meter22) maxContent() int {
	if m.extension != nil {
		if m.increment != nil {
			return m.extension.Content + (256 << 20)
		}
		return m.extension.Content + (128 << 20)
	}
	return 32 << 20
}
func (m *meter22) maxFile() int {
	if m.extension != nil {
		return 32 << 20
	}
	return 4 << 20
}
func (m *meter22) maxChanges() int {
	if m.extension != nil {
		return 200
	}
	return 100
}

func loadAllowance24(dir string, m *meter22, cmd string, base allowance, image pin, b enrollmentPolicy) error {
	if m.locks != nil && !m.locks.ready {
		m.locks.tip.origin = m.parent
	}
	file := filepath.Join(dir, "extension24.dpapi")
	witness := filepath.Join(dir, "library23", "extension24.dpapi")
	if _, err := os.Lstat(file); os.IsNotExist(err) && cmd == "bind24" {
		if _, err := os.Lstat(witness); !os.IsNotExist(err) {
			return candidateDenied
		}
		return nil
	}
	sealed, e := readLabFile(file, 4096)
	if e != nil {
		return candidateDenied
	}
	twin, e := readLabFile(witness, 4096)
	if e != nil || !bytes.Equal(sealed, twin) {
		return candidateDenied
	}
	raw, e := unseal(sealed)
	var a allowance24
	if e != nil || json.Unmarshal(raw, &a) != nil || a.Origin != digest(base) || a.Count < 1858 || a.Count > 2048 || a.Index < 61 || a.Total < 0 || a.Total > 64<<20 || a.Content < 0 || a.Content > 32<<20 {
		return candidateDenied
	}
	m.extension = &a
	if observationBuild && m.readRenewal(dir, sealed) != nil {
		return candidateDenied
	}
	if m.readDeadline() <= time.Now().Unix() || b.Expires > m.readDeadline() {
		return candidateDenied
	}
	m.valid = checkRevocation(checkRevocation(m.valid, witness, sha256.Sum256(sealed)), file, sha256.Sum256(sealed))
	return nil
}
func checkRevocation(prior func() bool, path string, pin [32]byte) func() bool {
	return func() bool { b, e := readLabFile(path, 4096); return e == nil && sha256.Sum256(b) == pin && prior() }
}

func bindBuild24(j *libraryJournal, cmd string, dir string, grant [32]byte) error {
	m := j.meter
	if j.load() != nil || !j.head.Initialized {
		return candidateDenied
	}
	exe, e := os.Executable()
	if e != nil {
		return candidateDenied
	}
	var b enrollmentPolicy
	raw, e := readLabFile(filepath.Join(filepath.Dir(exe), "policy.json"), 4096)
	if e != nil || json.Unmarshal(raw, &b) != nil || b.Expires <= time.Now().Unix() {
		return candidateDenied
	}
	if m.extension == nil {
		if cmd != "bind24" || m.count < 1858 || j.head.Index < 61 || j.head.Changes < 34 || j.head.State != "confirmed" && j.head.State != "restricted" {
			return candidateDenied
		}
		// Reconstruct the exact origin of the inherited traffic chain.
		start, e := readLabFile(filepath.Join(m.dir, "0000.json"), 512)
		var first usage
		if e != nil || json.Unmarshal(start, &first) != nil {
			return candidateDenied
		}
		a := allowance24{first.Previous, m.parent, digest(j.head), m.count, m.total, m.content, j.head.Index, b.Expires}
		v, e := json.Marshal(a)
		if e != nil {
			return candidateDenied
		}
		enc, e := seal(v)
		if e != nil || create(filepath.Join(dir, "library23", "extension24.dpapi"), enc) != nil || create(filepath.Join(dir, "extension24.dpapi"), enc) != nil {
			return candidateDenied
		}
		m.extension = &a
	}
	// Enroll the client and core together with the broker digest and private
	// policy. A new build cannot rebase the existing traffic high-water mark.
	client := filepath.Dir(filepath.Dir(exe))
	hashes := [][32]byte{grant, m.limitsDigest()}
	if m.increment != nil {
		// This build runs outside the desktop installation. The operator
		// selects one sibling by name, never an IPC-supplied filesystem path.
		config := filepath.Join(filepath.Dir(exe), "desktop.name")
		leaf, e := readLabFile(config, 64)
		if e != nil || !regexp.MustCompile("^[A-Za-z][A-Za-z0-9-]{2,47}$").Match(leaf) {
			return candidateDenied
		}
		client = filepath.Join(client, string(leaf))
		if info, e := os.Lstat(client); e != nil || !info.IsDir() || info.Mode()&os.ModeSymlink != 0 {
			return candidateDenied
		}
		hashes = append(hashes, sha256.Sum256([]byte(client)))
		m.valid = checkRevocation(m.valid, config, sha256.Sum256(leaf))
	}
	for _, name := range []string{"OpenCfDriveCfLab.exe", "OpenCfDriveCfLab.dll", "OpenCfDrive.Core.dll"} {
		data, e := readLabFile(filepath.Join(client, name), 128<<20)
		if e != nil {
			return candidateDenied
		}
		hashes = append(hashes, sha256.Sum256(data))
	}
	sum := digest(hashes)
	path := filepath.Join(dir, fmt.Sprintf("client24-%x.dpapi", sum))
	if cmd == "bind24" {
		locked, e := seal(sum[:])
		if e != nil || create(path, locked) != nil {
			return candidateDenied
		}
		fmt.Printf("bound remaining=%d changes=%d objects=%d restricted=%d\n", m.maxRequests()-m.count, j.head.Changes, j.head.Budget.Objects, len(j.head.Restricted))
		return nil
	}
	locked, e := readLabFile(path, 4096)
	if e != nil {
		return candidateDenied
	}
	plain, e := unseal(locked)
	if e != nil || !bytes.Equal(plain, sum[:]) {
		return candidateDenied
	}
	m.valid = checkRevocation(m.valid, path, sha256.Sum256(locked))
	return nil
}

var active24 struct {
	locks prefixLocks
	pool  probe.LibraryPool
	input io.Reader
}

// A single inherited pipe only. Release the cross-process lease between
// frames and revalidate the grant, scope and both journals on every frame.
func streamLibrary24() error {
	active24.locks.dirs = map[string]*os.File{}
	defer active24.locks.close()
	defer active24.pool.Close()
	scanner := bufio.NewScanner(os.Stdin)
	scanner.Buffer(make([]byte, 65536), 46<<20)
	for {
		idle := time.AfterFunc(120*time.Second, func() { os.Exit(2) })
		more := scanner.Scan()
		if !idle.Stop() {
			return candidateDenied
		}
		if !more {
			return scanner.Err()
		}
		active24.input = bytes.NewReader(scanner.Bytes())
		if err := session("stream24"); err != nil {
			return err
		}
		active24.input = nil
		fmt.Fprintln(os.Stderr, "end")
	}
}
