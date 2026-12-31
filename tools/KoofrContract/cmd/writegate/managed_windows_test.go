//go:build windows && writelab && managed33 && hosted33

package main

import (
	"encoding/json"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

// The entire network service runs under SCM, outside the Go test process.
// The test process supplies a TLS endpoint and owns the administrative policy.
func TestManagedRecovery(t *testing.T) {
	if os.Getenv("LAB_RUNNER") != "github-hosted" || os.Getenv("RUNNER_OS") != "Windows" || os.Getenv("GITHUB_EVENT_NAME") != "pull_request" {
		t.Fatal("disposable Windows only")
	}
	var posts, created atomic.Int32
	server := dispatchServer(t, "service", &posts, &created)
	defer server.Close()
	start := time.Now().Unix()
	f := dispatchFixture{Start: start, Certificate: server.Certificate().Raw, Address: server.Listener.Addr().String()}
	j, _, n, r := f.create()
	b := binding33{Address: f.Address, Certificate: f.Certificate,
		Root: n.Config.Root, Mount: n.Mount, Email: n.Config.Email, Account: n.Account, Issued: start, Order: r, Held: j.head.Disposal.Permit, First: []byte("prior"), Current: []byte("current")}
	req, e := json.Marshal(b)
	if e != nil {
		t.Fatal("request")
	}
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
	if posts.Load() != 1 || created.Load() != 1 {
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
	var outcome struct {
		State         string
		Sent          bool
		Calls, Status int
		Reservation   recoveryReservation
	}
	raw, err := readLabFile(prefix+".result", 16384)
	if err != nil || json.Unmarshal(raw, &outcome) != nil || outcome.State != "receipt-and-observation" ||
		!outcome.Sent || outcome.Calls != 16 || outcome.Status != 200 || outcome.Reservation.Slots != 16 ||
		outcome.Reservation.First != 1 || outcome.Reservation.Changes != 4 || outcome.Reservation.Upload != len(r.Data) {
		t.Fatal("invalid settlement")
	}
	t.Log("Managed creation: 16 requests, one POST, independent readback, restart refused, audit retained.")
}
