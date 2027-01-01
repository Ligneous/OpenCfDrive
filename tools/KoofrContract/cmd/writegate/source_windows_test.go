//go:build windows && writelab && managed33 && hosted33 && !metadata28 && !delegate29 && !held28

package main

import (
	"encoding/json"
	"fmt"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestFencedTransfer35(t *testing.T) {
	t.Setenv("COLLISION33", "yes")
	peer := httptest.NewTLSServer(nil)
	defer peer.Close()
	var b binding33
	if json.Unmarshal(serviceRequest33(t, peer.Listener.Addr().String(), peer.Certificate().Raw), &b) != nil {
		t.Fatal("binding")
	}
	for _, interrupt := range []bool{false, true} {
		src := history34(t, b, strings.Repeat("a", 64), 21)
		meter := func() *meter22 {
			return &meter22{dir: filepath.Join(src.Dir, "slots"), extension: &src.Base, increment: &src.Increase, parent: src.Base.Origin, valid: func() bool { return true }}
		}
		m := meter()
		j := &libraryJournal{dir: src.Dir, meter: m, head: src.First}
		if m.load() != nil || j.load() != nil {
			t.Fatal("prefix")
		}
		owner := pin{Root: b.Root}
		owner.Empty.Mount = b.Mount
		owner.Empty.Account = b.Account
		proposal, e := sourceBill35(owner, j, b, src.Approval.ID, src.Approval.Image, src.Approval.Until)
		if e != nil || proposal != src.Approval {
			t.Fatal("independent cost")
		}
		owner.Root += "/new"
		if _, e = sourceBill35(owner, j, b, src.Approval.ID, src.Approval.Image, src.Approval.Until); e == nil {
			t.Fatal("scope drift")
		}
		active := true
		m.valid = func() bool { return active }
		raw, e := debitSource35(src.First, src.Dir, m, b, proposal, func(phase string) {
			if interrupt && phase == "fenced" {
				active = false
			}
		}, true)
		if interrupt != (e != nil) || meter().load() == nil {
			t.Fatal("legacy allocator reopened")
		}
		if _, err := src.debit(nil); err == nil {
			t.Fatal("legacy cut replay")
		}
		if !interrupt {
			var paid handoff34
			if json.Unmarshal(raw, &paid) != nil || !paid.valid(b, proposal.Image, proposal.ID) || paid.After.Requests != proposal.Before.Requests+32 {
				t.Fatal("paid cut")
			}
		}
	}
}

func TestBoundPair35(t *testing.T) {
	t.Setenv("COLLISION33", "yes")
	var b binding33
	peer := httptest.NewTLSServer(nil)
	defer peer.Close()
	if json.Unmarshal(serviceRequest33(t, peer.Listener.Addr().String(), peer.Certificate().Raw), &b) != nil {
		t.Fatal("template")
	}
	b.Certificate = nil
	b.ServerKey = strings.Repeat("f", 64)
	b.Mount = "experiment"
	b.Email = "fixture@example.invalid"
	b.ExcludedMount = "exclude"
	b.ExcludedAccount = digest("excluded")
	b.Address = "8.8.8.8:443"
	b.Issued = 0
	save := approvedPair35
	defer func() { approvedPair35 = save }()
	approvedPair35 = fmt.Sprintf("%x", digest(b))
	b.Issued = time.Now().Unix()
	d := deployment33{Version: 35, Request: fmt.Sprintf("%x", digest(b)), Until: b.Issued + 900}
	if b.allowed(d) != liveBuild35 {
		t.Fatal("paired profile")
	}
	tunnel := b
	tunnel.Issued = 0
	tunnel.Address, tunnel.Tunnel = "198.18.0.1:443", true
	approvedPair35 = fmt.Sprintf("%x", digest(tunnel))
	route := fmt.Sprintf(`{"Mode":"Recovery","Transport":"tcp4","Port":443,"Destination":"198.18.0.1","Tunnel":true,"ServerKey":"%s"}`, b.ServerKey)
	if tunnel.live35() != liveBuild35 || !tunnel.routeMatches35([]byte(route)) ||
		tunnel.routeMatches35([]byte(strings.Replace(route, b.ServerKey, strings.Repeat("a", 64), 1))) {
		t.Fatal("tunnel route binding")
	}
	tunnel.ServerKey = ""
	approvedPair35 = fmt.Sprintf("%x", digest(tunnel))
	if tunnel.live35() {
		t.Fatal("missing peer identity")
	}
	for _, ip := range []string{"198.18.0.1:443", "127.0.0.1:443", "8.8.8.8:80", "[::1]:443", "192.0.2.1:443"} {
		other := b
		other.Address = ip
		other.Issued = 0
		approvedPair35 = fmt.Sprintf("%x", digest(other))
		if other.live35() {
			t.Fatal("address admission")
		}
	}
	approvedPair35 = ""
	if b.allowed(d) {
		t.Fatal("unbound image")
	}
}
