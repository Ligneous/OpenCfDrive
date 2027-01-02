//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"bytes"
	"crypto/rand"
	"crypto/rsa"
	"crypto/sha256"
	"crypto/x509"
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows"
)

// A service key belongs to one purpose, installation, executable and policy.
// No sender-side IPC request can select a key, a password or an account.
type senderVault34 struct {
	base, sid, policy string
}

func (a service33) senderVault34() (senderVault34, error) {
	var empty senderVault34
	if a.role != sender33 || a.issuer || !filepath.IsAbs(a.base) {
		return empty, candidateDenied
	}
	user, e := windows.GetCurrentProcessToken().GetTokenUser()
	want, _, _, err := windows.LookupSID("", "NT SERVICE\\"+sender33)
	if e != nil || err != nil || !user.User.Sid.Equals(want) {
		return empty, candidateDenied
	}
	policy, e := readLabFile(filepath.Join(a.base, "policy.json"), 2048)
	if e != nil {
		return empty, candidateDenied
	}
	return senderVault34{a.base, want.String(), fingerprint33(policy)}, nil
}

func (v senderVault34) file(name string) string {
	return filepath.Join(v.base, "Vault", name)
}

func (v senderVault34) binding() string {
	return strings.Join([]string{vaultPurpose34, v.sid, v.base, v.policy}, "|")
}

func (a service33) provisionVault34() error {
	v, err := a.senderVault34()
	if err != nil {
		return candidateDenied
	}
	return v.generate()
}

func (v senderVault34) generate() error {
	for _, name := range []string{"key.dpapi", "public.der", "enrollment.active", "revoked"} {
		if !missingRecord(v.file(name)) {
			return candidateDenied
		}
	}
	key, err := rsa.GenerateKey(rand.Reader, 3072)
	if err != nil {
		return candidateDenied
	}
	private := x509.MarshalPKCS1PrivateKey(key)
	defer clear(private)
	sealed, err := protectLab(private, v.binding(), true)
	pub, e := x509.MarshalPKIXPublicKey(&key.PublicKey)
	if err != nil || e != nil || create(v.file("key.dpapi"), sealed) != nil || create(v.file("public.der"), pub) != nil {
		return candidateDenied
	}
	return nil
}

func (a service33) openVault34(active func() bool) ([]byte, func() bool, error) {
	v, err := a.senderVault34()
	if err != nil {
		return nil, nil, candidateDenied
	}
	return v.open(active)
}

// The installer makes Vault read-only to the sender before enrollment.
// Rotation permanently tombstones the old ciphertext before activating another.
// Re-check the pinned generation and revocation before each operation.
func (v senderVault34) open(active func() bool) ([]byte, func() bool, error) {
	if active == nil || !active() || !missingRecord(v.file("revoked")) {
		return nil, nil, candidateDenied
	}
	cipher, e := readLabFile(v.file("enrollment.active"), 384)
	if e != nil || len(cipher) != 384 {
		return nil, nil, candidateDenied
	}
	retired := v.file("retired-" + fingerprint33(cipher))
	if !missingRecord(retired) {
		return nil, nil, candidateDenied
	}
	sealed, e := readLabFile(v.file("key.dpapi"), 8192)
	pub, f := readLabFile(v.file("public.der"), 1024)
	if e != nil || f != nil {
		return nil, nil, candidateDenied
	}
	private, e := protectLab(sealed, v.binding(), false)
	defer clear(private)
	if e != nil {
		return nil, nil, candidateDenied
	}
	key, err := x509.ParsePKCS1PrivateKey(private)
	if err != nil || key.N.BitLen() != 3072 {
		return nil, nil, candidateDenied
	}
	public, err := x509.MarshalPKIXPublicKey(&key.PublicKey)
	if err != nil || !bytes.Equal(pub, public) {
		return nil, nil, candidateDenied
	}
	pin := sha256.Sum256([]byte(v.binding() + "|" + fingerprint33(public)))
	plain, err := rsa.DecryptOAEP(sha256.New(), rand.Reader, key, cipher, nil)
	defer clear(plain)
	// The fixture build cannot use an enrolled account secret, even with a
	// structurally correct envelope encrypted to the current sender key.
	if err != nil || len(plain) <= len(pin) || !bytes.Equal(plain[:len(pin)], pin[:]) {
		return nil, nil, candidateDenied
	}
	password := plain[len(pin):]
	if liveBuild35 == bytes.Equal(password, []byte("fixture-only")) || len(password) < 8 || len(password) > 256 || bytes.IndexAny(password, "\x00\r\n") >= 0 {
		return nil, nil, candidateDenied
	}
	valid := func() bool {
		if !active() || !missingRecord(retired) || !missingRecord(v.file("revoked")) {
			return false
		}
		scope, e := readLabFile(filepath.Join(v.base, "policy.json"), 2048)
		if e != nil || fingerprint33(scope) != v.policy {
			return false
		}
		for name, original := range map[string][]byte{"public.der": pub, "key.dpapi": sealed, "enrollment.active": cipher} {
			data, err := readLabFile(v.file(name), int64(len(original)))
			if err != nil || !bytes.Equal(data, original) {
				return false
			}
		}
		return active()
	}
	if !valid() {
		return nil, nil, candidateDenied
	}
	return bytes.Clone(plain[len(pin):]), valid, nil
}
