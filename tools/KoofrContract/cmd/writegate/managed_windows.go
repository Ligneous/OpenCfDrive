//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

// Dedicated SCM entry. The normal command dispatcher is not linked here.
package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"errors"
	"os"
	"path/filepath"
	"runtime/debug"
	"strings"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

const issuer33 = "OCFDRecoveryIssuer33"
const sender33 = "OCFDRecoverySender33"

var routeProbe35 func(context.Context, bool, []byte) uint32

type service33 struct {
	role, peer, base string
	issuer           bool
}
type deployment33 struct {
	Version                             int
	ID, Image, Request, Transfer, Route string
	Until                               int64
}

func serviceMain35() {
	debug.SetTraceback("none")
	exe, err := os.Executable()
	ok, e := svc.IsWindowsService()
	if err != nil || e != nil || !ok || len(os.Args) != 1 {
		os.Exit(1)
	}
	role := strings.TrimSuffix(filepath.Base(exe), ".exe")
	a := service33{role, sender33, filepath.Dir(exe), role == issuer33}
	if !a.issuer {
		a.peer = issuer33
	}
	if role != issuer33 && role != sender33 || svc.Run(role, a) != nil {
		os.Exit(1)
	}
}

func (a service33) Execute(args []string, events <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {
	status <- svc.Status{State: svc.StartPending}
	if len(args) != 1 || !strings.EqualFold(args[0], a.role) {
		return true, 2
	}
	token, e := windows.GetCurrentProcessToken().GetTokenUser()
	sid, _, _, err := windows.LookupSID("", "NT SERVICE\\"+a.role)
	if err != nil || e != nil || !token.User.Sid.Equals(sid) {
		return true, 3
	}
	status <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop}
	ctx, cancel := context.WithTimeout(context.Background(), 90*time.Second)
	defer cancel()
	done := make(chan uint32, 1)
	go func() { done <- a.entry(ctx) }()
	for {
		select {
		case code := <-done:
			status <- svc.Status{State: svc.StopPending}
			return code != 0, code
		case msg := <-events:
			if msg.Cmd == svc.Stop {
				cancel()
				return true, 4
			}
			if msg.Cmd == svc.Interrogate {
				status <- msg.CurrentStatus
			}
		case <-ctx.Done():
			return true, 5
		}
	}
}

// Check the service actually owning the other end, not a PID in a message.
// The installer grants only SERVICE_QUERY_STATUS across the two virtual users.
func (a service33) verify(pid uint32) bool {
	h, e := windows.OpenSCManager(nil, nil, windows.SC_MANAGER_CONNECT)
	if e != nil {
		return false
	}
	defer windows.CloseServiceHandle(h)
	name, _ := windows.UTF16PtrFromString(a.peer)
	s, e := windows.OpenService(h, name, windows.SERVICE_QUERY_STATUS)
	if e != nil {
		return false
	}
	service := mgr.Service{Handle: s, Name: a.peer}
	defer service.Close()
	status, e := service.Query()
	return e == nil && pid != 0 && status.ProcessId == pid && status.State == svc.Running
}

func (a service33) channel(ctx context.Context, id string) (*os.File, error) {
	name, _ := windows.UTF16PtrFromString("\\\\.\\pipe\\OCFDRecovery33-" + id)
	var pid uint32
	var h windows.Handle
	var e error
	if a.issuer {
		sid, _, _, err := windows.LookupSID("", "NT SERVICE\\"+a.peer)
		if err != nil {
			return nil, err
		}
		sd, err := windows.SecurityDescriptorFromString("D:P(D;;GA;;;NU)(A;;0x00100083;;;" + sid.String() + ")")
		if err != nil {
			return nil, err
		}
		sa := windows.SecurityAttributes{SecurityDescriptor: sd}
		sa.Length = uint32(unsafe.Sizeof(sa))
		h, e = windows.CreateNamedPipe(name, windows.PIPE_ACCESS_DUPLEX|windows.FILE_FLAG_FIRST_PIPE_INSTANCE,
			windows.PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, &sa)
		if e != nil {
			return nil, e
		}
		e = windows.ConnectNamedPipe(h, nil)
		if e == nil || errors.Is(e, windows.ERROR_PIPE_CONNECTED) {
			e = windows.GetNamedPipeClientProcessId(h, &pid)
		}
	} else {
		for {
			h, e = windows.CreateFile(name, windows.SYNCHRONIZE|windows.FILE_READ_ATTRIBUTES|windows.FILE_READ_DATA|windows.FILE_WRITE_DATA,
				0, nil, windows.OPEN_EXISTING, windows.SECURITY_SQOS_PRESENT|windows.SECURITY_IDENTIFICATION, 0)
			if e == nil {
				break
			}
			if !errors.Is(e, windows.ERROR_FILE_NOT_FOUND) {
				return nil, e
			}
			select {
			case <-time.After(80 * time.Millisecond):
			case <-ctx.Done():
				return nil, ctx.Err()
			}
		}
		e = windows.GetNamedPipeServerProcessId(h, &pid)
	}
	if e != nil || !a.verify(pid) {
		windows.CloseHandle(h)
		return nil, candidateDenied
	}
	return os.NewFile(uintptr(h), "recovery"), nil
}

func fingerprint33(b []byte) string { v := sha256.Sum256(b); return hex.EncodeToString(v[:]) }

func (a service33) run(ctx context.Context) uint32 {
	file := func(name string) string { return filepath.Join(a.base, name) }
	raw, err := readLabFile(file("policy.json"), 2048)
	var d deployment33
	if err != nil || json.Unmarshal(raw, &d) != nil || !validOperation(d.ID) || d.Version != 33+2*boolInt(liveBuild35) || time.Now().Unix() >= d.Until || d.Until > time.Now().Unix()+900 {
		return 10
	}
	exe, err := readLabFile(file(a.role+".exe"), 64<<20)
	if err != nil || fingerprint33(exe) != d.Image {
		return 11
	}
	req, e := readLabFile(file("request.json"), 3<<20)
	var b binding33
	if e != nil || fingerprint33(req) != d.Request || json.Unmarshal(req, &b) != nil {
		return 12
	}
	active := func(phase string) bool {
		mark, e := readLabFile(file(phase), 80)
		route, er := readLabFile(file("route.json"), 4096)
		pin, ep := readLabFile(file("policy.json"), 2048)
		return er == nil && ep == nil && (!liveBuild35 || b.routeMatches35(route)) && fingerprint33(pin) == fingerprint33(raw) &&
			fingerprint33(route) == d.Route && ctx.Err() == nil && e == nil && string(mark) == fingerprint33(raw) && time.Now().Unix() < d.Until
	}
	// The other role's private files must not be accessible even on first use.
	other := "Vault"
	if !a.issuer {
		other = "Authority"
	}
	if _, e := os.ReadFile(file(filepath.Join(other, "canary"))); !errors.Is(e, os.ErrPermission) {
		return 13
	}
	if liveBuild35 && active("network-proof") {
		route, err := readLabFile(file("route.json"), 4096)
		if err != nil || fingerprint33(route) != d.Route || routeProbe35 == nil || !b.live35() || b.Issued != 0 ||
			!missingRecord(file("enabled")) || !missingRecord(file("provision")) || d.Transfer != "" {
			return 60
		}
		return routeProbe35(ctx, a.issuer, route)
	}
	if !b.allowed(d) {
		return 12
	}
	if active("provision") && missingRecord(file("enabled")) {
		if !liveBuild35 && routeProbe35 != nil {
			route, err := readLabFile(file("route.json"), 4096)
			if err != nil || fingerprint33(route) != d.Route {
				return 60
			}
			if code := routeProbe35(ctx, a.issuer, route); code != 0 {
				return code
			}
		}
		return a.provision(b, d)
	}
	if !active("enabled") || !missingRecord(file("provision")) {
		return 14
	}
	pub, e := readLabFile(file("public.key"), 32)
	if e != nil || len(pub) != 32 {
		return 15
	}
	conn, e := a.channel(ctx, d.ID)
	if e != nil {
		var errno windows.Errno
		if errors.As(e, &errno) && errno > 0 && errno < 65536 {
			return 1000 + uint32(errno)
		}
		return 16
	}
	defer conn.Close()
	valid := func() bool { return active("enabled") }
	if !valid() {
		return 17
	}
	pipe := recoveryPipe{conn, conn}
	if a.issuer {
		return a.issue(ctx, b, d, sha256.Sum256(raw), pub, pipe, valid)
	}
	return a.deliver(ctx, b, d, sha256.Sum256(raw), pub, pipe, valid)
}
