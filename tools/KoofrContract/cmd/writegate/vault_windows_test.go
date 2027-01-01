//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"crypto/rand"
	"crypto/rsa"
	"crypto/sha256"
	"crypto/x509"
	"os"
	"path/filepath"
	"testing"
)

func TestVault34(t *testing.T) {
	base := t.TempDir()
	policy := []byte("installation/policy/image-a")
	v := senderVault34{base, "test-service-a", fingerprint33(policy)}
	if os.Mkdir(v.file(""), 0700) != nil || create(filepath.Join(base, "policy.json"), policy) != nil {
		t.Fatal("fixture")
	}
	active := func() bool { return true }
	deny := func(s senderVault34) {
		t.Helper()
		secret, check, e := s.open(active)
		if e == nil || secret != nil || check != nil {
			t.Fatal("unexpected credential")
		}
	}
	issuer := service33{role: issuer33, issuer: true, base: base}
	if issuer.provisionVault34() == nil {
		t.Fatal("issuer")
	}
	if _, _, e := issuer.openVault34(active); e == nil {
		t.Fatal("issuer open")
	}
	deny(v)
	if v.generate() != nil || v.generate() == nil {
		t.Fatal("single provisioning")
	}
	deny(v)
	pub, e := readLabFile(v.file("public.der"), 1024)
	if e != nil {
		t.Fatal("public key")
	}
	k, e := x509.ParsePKIXPublicKey(pub)
	if e != nil {
		t.Fatal("spki")
	}
	wrap := func(context, pass string) []byte {
		t.Helper()
		header := sha256.Sum256([]byte(context + "|" + fingerprint33(pub)))
		raw, e := rsa.EncryptOAEP(sha256.New(), rand.Reader, k.(*rsa.PublicKey), append(header[:], pass...), nil)
		if e != nil {
			t.Fatal("seal")
		}
		return raw
	}
	put := func(name string, data []byte) {
		t.Helper()
		if os.WriteFile(v.file(name), data, 0600) != nil {
			t.Fatal("write fixture")
		}
	}
	open := func() func() bool {
		t.Helper()
		plain, ok, e := v.open(active)
		defer clear(plain)
		if e != nil || string(plain) != "fixture-only" || !ok() {
			t.Fatal("sender restart")
		}
		return ok
	}
	slot := "enrollment.active"
	put(slot, wrap("unrelated-purpose", "fixture-only"))
	deny(v)
	put(slot, wrap(v.binding(), "incorrect-fixture"))
	deny(v)
	first := wrap(v.binding(), "fixture-only")
	put(slot, first)
	original := open()
	open()
	if os.WriteFile(filepath.Join(base, "policy.json"), []byte("changed-policy"), 0600) != nil || original() {
		t.Fatal("policy replacement")
	}
	deny(v)
	if os.WriteFile(filepath.Join(base, "policy.json"), policy, 0600) != nil {
		t.Fatal("restore fixture")
	}
	if os.Rename(v.file("key.dpapi"), v.file("missing")) != nil || original() {
		t.Fatal("private key unavailable")
	}
	deny(v)
	if os.Rename(v.file("missing"), v.file("key.dpapi")) != nil {
		t.Fatal("private key restore")
	}
	copyCipher := append([]byte(nil), first...)
	copyCipher[len(copyCipher)-1] ^= 1
	put(slot, copyCipher)
	deny(v)
	put(slot, first)
	bad := v
	bad.sid = "test-service-b"
	deny(bad)
	bad = v
	bad.policy = fingerprint33([]byte("installation/policy/image-b"))
	deny(bad)
	other := senderVault34{t.TempDir(), v.sid, v.policy}
	if os.Mkdir(other.file(""), 0700) != nil || create(filepath.Join(other.base, "policy.json"), policy) != nil {
		t.Fatal("copy")
	}
	for _, name := range []string{"key.dpapi", "public.der", slot} {
		data, e := readLabFile(v.file(name), 8192)
		if e != nil || create(other.file(name), data) != nil {
			t.Fatal("clone")
		}
	}
	deny(other)
	if os.Rename(v.file(slot), v.file("retired-"+fingerprint33(first))) != nil || original() {
		t.Fatal("torn rotation")
	}
	deny(v)
	second := wrap(v.binding(), "fixture-only")
	put(slot, second)
	rotated := open()
	if original() {
		t.Fatal("old generation")
	}
	put(slot, first)
	deny(v)
	if rotated() {
		t.Fatal("restored ciphertext")
	}
	put(slot, second)
	if _, _, e := v.open(func() bool { return false }); e == nil {
		t.Fatal("inactive")
	}
	ok := open()
	put("revoked", []byte("retired"))
	if ok() {
		t.Fatal("revocation")
	}
	deny(v)
	if v.generate() == nil {
		t.Fatal("reinstall")
	}
	if create(other.file("revoked"), []byte("retired")) != nil {
		t.Fatal("revoked installation")
	}
	for _, name := range []string{"key.dpapi", "public.der", slot} {
		if os.Rename(other.file(name), other.file(name+".retired")) != nil {
			t.Fatal("archive fixture")
		}
	}
	if other.generate() == nil {
		t.Fatal("regeneration after key removal")
	}
}
