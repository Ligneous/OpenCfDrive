//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/netip"
	"path/filepath"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// Deployment-specific inputs come exclusively from administrator-owned files.
// The default build has no account transport. The separately pinned variant
// accepts only a reviewed paired challenge against the original scope.
type binding33 struct {
	Address            string
	Certificate        []byte
	Root, Mount, Email string
	Account            [32]byte
	Issued             int64
	Order              probe.LibraryRequest
	Second             *probe.LibraryRequest
	Held               disposalPermit
	First, Current     []byte
	ExcludedAccount    [32]byte
	ExcludedMount      string
	ServerKey          string
	Tunnel             bool
}

func (b binding33) allowed(d deployment33) bool {
	if liveBuild35 {
		return d.Version == 35 && b.live35() && d.Request == fmt.Sprintf("%x", digest(b)) && b.Issued <= time.Now().Unix() && d.Until > b.Issued && d.Until-b.Issued <= 900
	}
	ip, e := netip.ParseAddrPort(b.Address)
	return e == nil && ip.Addr() == netip.MustParseAddr("127.0.0.1") && ip.Port() > 0 &&
		b.Account == sha256.Sum256([]byte("fixture-user")) && b.Mount == "fixture" &&
		b.Email == "test@example.invalid" && b.Issued <= time.Now().Unix() && d.Until > b.Issued && d.Until-b.Issued <= 900 &&
		b.Order.Kind == "create" && b.Order.Prior == nil && len(b.Order.Data) > 0 && len(b.Order.Data) <= 1<<20 &&
		b.Order.SHA256 == probe.Hash(b.Order.Data) && validOperation(b.Order.ID)
}

func (a service33) provision(b binding33, d deployment33) uint32 {
	if !a.issuer {
		if a.provisionVault34() != nil {
			return 20
		}
		return 0
	}
	dir := filepath.Join(a.base, "Authority")
	pub, key, e := ed25519.GenerateKey(nil)
	if e != nil {
		return 21
	}
	defer clear(key)
	sealed, e := protectLab(key, "issuer33", true)
	if e != nil || create(filepath.Join(dir, "signer"), sealed) != nil {
		return 22
	}
	if _, err := a.transfer34(d, b); err != nil {
		return 23
	}
	if create(filepath.Join(dir, "verification"), pub) != nil {
		return 24
	}
	return 0
}

func (a service33) issue(ctx context.Context, b binding33, d deployment33, policy [32]byte, pub ed25519.PublicKey, pipe recoveryPipe, active func() bool) uint32 {
	dir := filepath.Join(a.base, "Authority")
	raw, e := readLabFile(filepath.Join(dir, "signer"), 8192)
	if e != nil {
		return 30
	}
	key, e := protectLab(raw, "issuer33", false)
	defer clear(key)
	if e != nil || len(key) != ed25519.PrivateKeySize || !bytes.Equal(pub, key[32:]) {
		return 31
	}
	var ready [1]byte
	if _, e := io.ReadFull(pipe.In, ready[:]); e != nil || ready[0] != 34 {
		return 36
	}
	cut, e := a.transfer34(d, b)
	if e != nil || !active() || !a.launch34(ctx, policy) {
		return 32
	}
	j, e := cut.accept34(dir, active)
	if e != nil {
		return 32
	}
	m := j.meter
	w := quarantineWitness{dir, pub, digest(j.head), policy, m.parent, m.count, d.Until}
	auth := recoveryAuthority{witness: w, condition: digest("loopback-only/create"), revoked: func() bool { return !active() }}
	if b.Second != nil {
		if auth.challenge(ctx, j, b, d, pipe, ed25519.PrivateKey(key)) != nil {
			return 35
		}
		return 0
	}
	plan, e := w.candidate(j, b.First, b.Current, j.head.Members, b.Order, b.Issued, d.Until)
	if e != nil {
		return 33
	}
	sign := func(h [32]byte) []byte { return ed25519.Sign(ed25519.PrivateKey(key), h[:]) }
	scope := digest([]string{b.Mount, b.Root + "/library23", b.Email})
	order := recoveryEnvelope{sealedProposal{plan, sign(digest(plan))}, b.Account, scope, m.limitsDigest(), auth.condition, digest(j.head.Members), nil}
	order.Signature = sign(order.signed())
	if auth.execute(ctx, j, b.First, b.Current, j.head.Members, b.Order, order, b.Account, scope, pipe) != nil {
		return 34
	}
	return 0
}

func (a service33) deliver(ctx context.Context, b binding33, d deployment33, policy [32]byte, pub ed25519.PublicKey, pipe recoveryPipe, active func() bool) uint32 {
	secret, valid, e := a.openVault34(active)
	defer clear(secret)
	if e != nil || !valid() || !b.allowed(d) {
		return 41
	}
	active = valid
	if n, err := pipe.Out.Write([]byte{34}); err != nil || n != 1 {
		return 45
	}
	if liveBuild35 {
		cfg := probe.Config{Email: b.Email, Root: b.Root, Password: string(secret), ProtectedAccount: b.ExcludedAccount, ProtectedMount: b.ExcludedMount}
		n := probe.Recovery{Config: cfg, Account: b.Account, Mount: b.Mount, Destination: b.Address, Active: valid, ServerKey: b.ServerKey}
		if pipe.compete(ctx, b, d, n, policy, pub) != nil {
			return 44
		}
		return 0
	}
	cert, e := x509.ParseCertificate(b.Certificate)
	if e != nil {
		return 42
	}
	pool := x509.NewCertPool()
	pool.AddCert(cert)
	t := &http.Transport{TLSClientConfig: &tls.Config{RootCAs: pool, ServerName: "example.com", MinVersion: tls.VersionTLS12},
		DialContext: func(ctx context.Context, network, destination string) (net.Conn, error) {
			if network != "tcp" || destination != "app.koofr.net:443" || !active() {
				return nil, candidateDenied
			}
			return (&net.Dialer{}).DialContext(ctx, "tcp4", b.Address)
		}}
	cfg := probe.Config{Email: b.Email, Root: b.Root, Password: string(secret), ProtectedMount: "other", ProtectedAccount: digest("excluded")}
	n := probe.Recovery{Config: cfg, Account: b.Account, Mount: b.Mount, TestTransport: t}
	if b.Second != nil {
		if pipe.compete(ctx, b, d, n, policy, pub) != nil {
			return 44
		}
		return 0
	}
	if pipe.transmit(ctx, n, pub, policy, digest("loopback-only/create")) != nil {
		return 43
	}
	return 0
}
