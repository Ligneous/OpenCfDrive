//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"net"
	"net/http"
	"net/netip"
	"os"
	"path/filepath"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// Deployment-specific inputs come exclusively from administrator-owned files.
// This build has no real account transport. Enabling a production destination
// requires a reviewed conflict contract and a witnessed historical allocation.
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
}

func (b binding33) allowed(d deployment33) bool {
	ip, e := netip.ParseAddrPort(b.Address)
	return e == nil && ip.Addr() == netip.MustParseAddr("127.0.0.1") && ip.Port() > 0 &&
		b.Account == sha256.Sum256([]byte("fixture-user")) && b.Mount == "fixture" &&
		b.Email == "test@example.invalid" && b.Issued <= time.Now().Unix() && d.Until > b.Issued && d.Until-b.Issued <= 900 &&
		b.Order.Kind == "create" && b.Order.Prior == nil && len(b.Order.Data) > 0 && len(b.Order.Data) <= 1<<20 &&
		b.Order.SHA256 == probe.Hash(b.Order.Data) && validOperation(b.Order.ID)
}

func (a service33) provision(b binding33) uint32 {
	if !a.issuer {
		enc, e := protectLab([]byte("fixture-only"), "sender33", true)
		if e != nil || create(filepath.Join(a.base, "Vault", "credential"), enc) != nil {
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
	if !seedHistory33(dir, b) {
		return 23
	}
	if create(filepath.Join(dir, "verification"), pub) != nil {
		return 24
	}
	return 0
}

// Populate the disposable account with a sealed dual journal and a real
// response meter prefix. This function never opens the interactive user's store.
func seedHistory33(dir string, b binding33) bool {
	m := meter33(dir, func() bool { return true })
	if m.reserve(16384) != nil || m.record(5) != nil {
		return false
	}
	j := journal33(dir, m)
	held := b.Held
	for i, id := range []string{held.Create, held.Replace, held.Challenge} {
		next := j.head
		next.Changes++
		next.State = "reserved"
		next.Intent = probe.LibraryRequest{Kind: []string{"create", "replace", "challenge-remove"}[i], Path: held.Current.Path, ID: id}
		next.Disposable = ""
		if i == 2 {
			next.Intent.Prior = &held.Current
		}
		if j.append(next) != nil {
			return false
		}
		if i == 2 {
			next.State = "challenge-held"
			next.Disposal = &disposal{Permit: held, Sent: 1}
			next.Restricted = []string{held.Current.Path}
			next.Budget.Headroom = 10 << 20
			return j.append(next) == nil
		}
		next.State = "answered"
		if j.append(next) != nil {
			return false
		}
		next.State = "confirmed"
		next.Initialized = true
		obj := held.Current
		if i == 0 {
			obj = held.First
			next.Disposable = id
		}
		next.Members = probe.Catalog{obj.Path: obj}
		if j.append(next) != nil {
			return false
		}
	}
	return false
}

func meter33(dir string, active func() bool) *meter22 {
	return &meter22{dir: filepath.Join(dir, "slots"), parent: digest("original"), valid: active, extension: &allowance24{}, increment: &increment26{}}
}
func journal33(dir string, m *meter22) *libraryJournal {
	return &libraryJournal{dir: dir, meter: m, head: libraryEvent{Binding: digest("synthetic scope")}}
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
	m := meter33(dir, active)
	m.extension.Until = d.Until
	m.locks = &prefixLocks{dirs: map[string]*os.File{}}
	defer m.locks.close()
	j := journal33(dir, m)
	if !active() || m.load() != nil || j.load() != nil || m.count != 1 || j.head.Disposal == nil || j.head.Disposal.Permit != b.Held {
		return 32
	}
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
	raw, e := readLabFile(filepath.Join(a.base, "Vault", "credential"), 8192)
	if e != nil {
		return 40
	}
	secret, e := protectLab(raw, "sender33", false)
	defer clear(secret)
	if e != nil || string(secret) != "fixture-only" || !b.allowed(d) {
		return 41
	}
	cert, e := x509.ParseCertificate(b.Certificate)
	if e != nil {
		return 42
	}
	pool := x509.NewCertPool()
	pool.AddCert(cert)
	t := &http.Transport{TLSClientConfig: &tls.Config{RootCAs: pool, ServerName: "example.com", MinVersion: tls.VersionTLS12},
		DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
			if !active() {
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
