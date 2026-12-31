//go:build windows && writelab && managed33 && hosted33

package main

import (
	"encoding/json"
	probe "example.org/koofrcontract/internal/writeprobe"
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
	server := dispatchServer(t, scenario, &posts, &created)
	defer server.Close()
	req := serviceRequest33(t, server.Listener.Addr().String(), server.Certificate().Raw)
	path := filepath.Join(t.TempDir(), "request.json")
	if create(path, req) != nil {
		t.Fatal("policy")
	}
	cmd := exec.Command("pwsh", "-NoProfile", "-NonInteractive", "-File", "../../ManagedRecovery.ps1", "-Request", path, "-RequestHash", fingerprint33(req))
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
	if scenario == "collision" {
		var c collisionResult
		raw, err := readLabFile(prefix+".result", 16384)
		if err != nil || json.Unmarshal(raw, &c) != nil || c.State != "one-create-one-conflict-observed" || c.Winner != 0 || !c.Sent || c.Status != [2]int{200, 409} || c.Calls != 23 ||
			c.Reservation.Slots != 32 || c.Reservation.First != 1 || c.Reservation.Changes != 5 || c.Reservation.Upload != 72 {
			t.Fatal("collision receipt")
		}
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
	if err != nil || json.Unmarshal(raw, &outcome) != nil || outcome.State != "receipt-and-observation" ||
		!outcome.Sent || outcome.Calls != 16 || outcome.Status != 200 || outcome.Reservation.Slots != 16 ||
		outcome.Reservation.First != 1 || outcome.Reservation.Changes != 4 || outcome.Reservation.Upload != len("distinct synthetic bytes") {
		t.Fatal("invalid settlement")
	}
	t.Log("Managed creation: 16 requests, one POST, independent readback, restart refused, audit retained.")
}
