//go:build windows && writelab && managed33 && source35 && !metadata28 && !delegate29 && !held28 && !routeprobe35

package main

import (
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"runtime/debug"
	"strings"
	"time"

	"golang.org/x/sys/windows"
)

func (a service33) entry(context.Context) uint32 { return 1 }

// Separate offline executable, no service dispatcher. A reviewed build pins
// one manifest. The preflight has no ability to authorize a subsequent cut.
var approvedCut35 string

type sourceOrder35 struct {
	ID, Image, Route, Request string
	Until                     int64
	Before                    cursor34
	History, Limits, Origin   [32]byte
}

func main() {
	debug.SetTraceback("none")
	if len(os.Args) != 2 || (os.Args[1] != "check" && os.Args[1] != "commit") || export35(os.Args[1] == "commit") != nil {
		fmt.Println("Source not released. Preserve all evidence.")
		os.Exit(1)
	}
}

func export35(commit bool) error {
	root, err := windows.KnownFolderPath(windows.FOLDERID_ProgramFiles, 0)
	if err != nil || !windows.GetCurrentProcessToken().IsElevated() {
		return candidateDenied
	}
	base := filepath.Join(root, "OpenCfDrive.Recovery33")
	folder := filepath.Join(base, "Import")
	exe, e := os.Executable()
	if e != nil || !strings.EqualFold(exe, filepath.Join(folder, "source35.exe")) {
		return candidateDenied
	}
	raw, e := readLabFile(filepath.Join(folder, "order.json"), 4096)
	var order sourceOrder35
	if e != nil || !validDigest34(approvedCut35) || fingerprint33(raw) != approvedCut35 || json.Unmarshal(raw, &order) != nil {
		return candidateDenied
	}
	ask, e := readLabFile(filepath.Join(folder, "template.json"), 3<<20)
	var b binding33
	if e != nil || fingerprint33(ask) != order.Request || json.Unmarshal(ask, &b) != nil || b.Issued != 0 || digest(b) != sha256.Sum256(ask) || !b.live35() {
		return candidateDenied
	}
	route, e := readLabFile(filepath.Join(base, "route.json"), 4096)
	if e != nil || fingerprint33(route) != order.Route || !b.routeMatches35(route) {
		return candidateDenied
	}
	for _, role := range []string{issuer33, sender33} {
		exe, e := readLabFile(filepath.Join(base, role+".exe"), 64<<20)
		if e != nil || fingerprint33(exe) != order.Image {
			return candidateDenied
		}
	}
	for _, marker := range []string{filepath.Join(folder, "handoff.json"), filepath.Join(base, "enabled"), base + ".spent-" + b.Held.Challenge} {
		if !missingRecord(marker) {
			return candidateDenied
		}
	}
	dir, e := candidateDirectory()
	if e != nil {
		return candidateDenied
	}
	return withSource35(dir, func(owner pin, initial libraryEvent, j *libraryJournal) error {
		b.Issued = time.Now().Unix()
		if b.Issued+900 > order.Until {
			return candidateDenied
		}
		grant, e := sourceBill35(owner, j, b, order.ID, order.Image, b.Issued+900)
		if e != nil || grant.Before != order.Before || grant.Origin != order.Origin || grant.Source != order.History || grant.Limits != order.Limits {
			return candidateDenied
		}
		if !commit {
			return nil
		}
		// Independent administrator-owned claim survives retirement of the
		// installation. Fail closed even on interruption before the first debit.
		if create(base+".allocated-"+b.Held.Challenge, []byte(approvedCut35)) != nil {
			return candidateDenied
		}
		paid, e := debitSource35(initial, j.dir, j.meter, b, grant, nil, true)
		if e != nil {
			return candidateDenied
		}
		var cut handoff34
		if json.Unmarshal(paid, &cut) != nil || !cut.valid(b, order.Image, order.ID) || cut.After.Requests != order.Before.Requests+32 {
			return candidateDenied
		}
		orderBytes, e := json.Marshal(b)
		if e != nil || create(filepath.Join(base, "request.json"), orderBytes) != nil {
			return candidateDenied
		}
		return create(filepath.Join(folder, "handoff.json"), paid)
	})
}
