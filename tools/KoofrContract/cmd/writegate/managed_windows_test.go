//go:build windows && writelab && managed33 && hosted33

package main

import (
	"bytes"
	"encoding/json"
	probe "example.org/koofrcontract/internal/writeprobe"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// Non-elevated loopback peer for a separately approved local service test.
// It cannot install services, read retired evidence or initiate cloud requests.
func TestLocalRecoveryEndpoint(t *testing.T) {
	dir := os.Getenv("OCFD_LOOPBACK_DIRECTORY")
	if !filepath.IsAbs(dir) || os.Getenv("GITHUB_ACTIONS") != "" {
		t.Fatal("missing local staging directory")
	}
	var posts, created atomic.Int32
	if os.Getenv("COLLISION33") != "" {
		t.Fatal("local deployment is single-only")
	}
	server := dispatchServer(t, "service", &posts, &created)
	defer server.Close()
	req := serviceRequest33(t, server.Listener.Addr().String(), server.Certificate().Raw)
	if create(filepath.Join(dir, "request.json"), req) != nil {
		t.Fatal("duplicate")
	}
	deadline := time.Now().Add(5 * time.Minute)
	for missingRecord(filepath.Join(dir, "retired")) && time.Now().Before(deadline) {
		time.Sleep(250 * time.Millisecond)
	}
	if missingRecord(filepath.Join(dir, "retired")) || posts.Load() != 1 || created.Load() != 1 {
		t.Fatal("dispatch count or retirement")
	}
}

func serviceRequest33(t *testing.T, address string, certificate []byte) []byte {
	t.Helper()
	start := time.Now().Unix()
	f := dispatchFixture{Start: start, Certificate: certificate, Address: address}
	j, _, n, r := f.create()
	b := binding33{Address: f.Address, Certificate: f.Certificate, Root: n.Config.Root, Mount: n.Mount, Email: n.Config.Email, Account: n.Account, Issued: start, Order: r, Held: j.head.Disposal.Permit, First: []byte("prior"), Current: []byte("current")}
	if os.Getenv("COLLISION33") == "yes" {
		b.Order.Data = []byte(strings.Repeat("A", 36))
		b.Order.SHA256 = probe.Hash(b.Order.Data)
		other := b.Order
		other.ID = strings.Repeat("6", 32)
		other.Data = []byte(strings.Repeat("B", 36))
		other.SHA256 = probe.Hash(other.Data)
		b.Second = &other
	}
	req, e := json.Marshal(b)
	if e != nil {
		t.Fatal("request")
	}
	return req
}

// The entire network service runs under SCM, outside the Go test process.
// The test process supplies a TLS endpoint and owns the administrative policy.
func TestManagedRecovery(t *testing.T) {
	if os.Getenv("LAB_RUNNER") != "github-hosted" || os.Getenv("RUNNER_OS") != "Windows" || os.Getenv("GITHUB_EVENT_NAME") != "pull_request" {
		t.Fatal("disposable Windows only")
	}
	var posts, created atomic.Int32
	scenario := "service"
	if os.Getenv("COLLISION33") == "yes" {
		scenario = "collision"
	}
	if os.Getenv("COLLISION33") == "lost" {
		scenario = "sender-killed"
	}
	path := filepath.Join(t.TempDir(), "request.json")
	server := dispatchServer(t, scenario, &posts, &created, func() {
		if create(path+".committed", []byte("synthetic commit")) != nil {
			t.Error("unexpected second commit")
		}
	})
	defer server.Close()
	req := serviceRequest33(t, server.Listener.Addr().String(), server.Certificate().Raw)
	var b binding33
	if json.Unmarshal(req, &b) != nil {
		t.Fatal("decode")
	}
	image, e := os.ReadFile(filepath.Join(os.Getenv("RUNNER_TEMP"), "recovery33.exe"))
	if e != nil {
		t.Fatal("image")
	}
	start := time.Now()
	source := history34(t, b, fingerprint33(image), scaledPrefix34)
	var paid []byte
	var err error
	if os.Getenv("PROBE35") == "handshake" {
		m := &meter22{extension: &source.Base, increment: &source.Increase, dir: filepath.Join(source.Dir, "slots"), valid: func() bool { return true }}
		paid, err = debitSource35(source.First, source.Dir, m, b, source.Approval, nil, true)
		if _, e := source.debit(nil); e == nil {
			t.Fatal("source still active")
		}
	} else {
		paid, err = source.debit(nil)
	}
	var snapshot handoff34
	if err != nil || json.Unmarshal(paid, &snapshot) != nil || !snapshot.valid(b, source.Approval.Image, source.Approval.ID) {
		t.Fatal("handoff")
	}
	cut := filepath.Join(filepath.Dir(path), "transfer.json")
	if create(cut, paid) != nil {
		t.Fatal("transfer")
	}
	t.Logf("Source verified %d old responses, %d journal pairs, reserved through %d in %s", snapshot.Before.Requests, snapshot.Head.Index, snapshot.After.Requests, time.Since(start))
	if create(path, req) != nil {
		t.Fatal("policy")
	}
	cmd := exec.Command("pwsh", "-NoProfile", "-NonInteractive", "-File", "../../ManagedRecovery.ps1", "-Request", path, "-RequestHash", fingerprint33(req), "-Transfer", cut, "-TransferHash", fingerprint33(paid))
	cmd.Stdout = os.Stdout
	cmd.Stderr = os.Stderr
	if err := cmd.Run(); err != nil {
		t.Fatal("SCM acceptance", err)
	}
	if posts.Load() != int32(1+boolInt(scenario == "collision")) || created.Load() != 1 {
		t.Fatal("dispatch count")
	}
	base := filepath.Join(os.Getenv("ProgramFiles"), "OpenCfDrive.Recovery33")
	if !missingRecord(base) {
		t.Fatal("installation not retired")
	}
	retired, err := filepath.Glob(base + ".retired-*")
	if err != nil || len(retired) != 1 {
		t.Fatal("retired state")
	}
	prefix := filepath.Join(retired[0], "Authority", "isolate-"+strings.Repeat("3", 32))
	verify := func(res recoveryReservation) {
		if res.First != snapshot.Before.Requests || res.After != snapshot.After.Tip || res.Before != snapshot.Before.Tip || res.Changes != snapshot.Changes || res.Slots != snapshot.After.Requests-snapshot.Before.Requests || int64(res.Upload) != snapshot.Upload {
			t.Fatal("transfer mismatch")
		}
		for k := res.First * 2; k < 2*(res.First+res.Slots); k++ {
			name := fmt.Sprintf("%04d.json", k)
			src, e := os.ReadFile(filepath.Join(source.Dir, "slots", name))
			mirror, f := os.ReadFile(filepath.Join(retired[0], "Authority", "slots", name))
			if e != nil || f != nil || !bytes.Equal(src, mirror) {
				t.Fatal("mirror")
			}
		}
	}
	if scenario == "collision" {
		var c collisionResult
		raw, err := readLabFile(prefix+".result", 16384)
		if err != nil || json.Unmarshal(raw, &c) != nil || c.State != "one-create-one-conflict-observed" || c.Winner != 0 || !c.Sent || c.Status != [2]int{200, 409} || c.Calls != 23 ||
			c.Reservation.Slots != 32 || c.Reservation.First != scaledPrefix34 || c.Reservation.Changes != snapshot.Head.Changes+2 || c.Reservation.Upload != 72 {
			t.Fatal("collision receipt")
		}
		verify(c.Reservation)
		t.Log("Concurrent creation: 32 slots, 23 requests, two POSTs, one observed winner, no replay.")
		return
	}
	var outcome struct {
		State         string
		Sent          bool
		Calls, Status int
		Reservation   recoveryReservation
	}
	raw, err := readLabFile(prefix+".result", 16384)
	if scenario == "sender-killed" {
		if err != nil || json.Unmarshal(raw, &outcome) != nil || !outcome.Sent || outcome.Status != 0 || outcome.Calls != 7 ||
			outcome.State != "unknown" || !missingRecord(prefix+".headers") || !missingRecord(prefix+".observation") {
			t.Fatal("unexpected response evidence")
		}
		verify(outcome.Reservation)
		t.Log("Sender killed after synthetic commit. One POST, 7 calls, 16 slots retained. Unknown outcome persisted across restart.")
		return
	}
	if err != nil || json.Unmarshal(raw, &outcome) != nil || outcome.State != "receipt-and-observation" ||
		!outcome.Sent || outcome.Calls != 16 || outcome.Status != 200 || outcome.Reservation.Slots != 16 ||
		outcome.Reservation.First != scaledPrefix34 || outcome.Reservation.Changes != snapshot.Head.Changes+1 || outcome.Reservation.Upload != len("distinct synthetic bytes") {
		t.Fatal("invalid settlement")
	}
	verify(outcome.Reservation)
	t.Log("Managed creation: 16 requests, one POST, independent readback, restart refused, audit retained.")
}
