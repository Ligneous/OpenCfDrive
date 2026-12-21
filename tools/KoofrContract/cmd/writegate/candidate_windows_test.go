//go:build windows && writelab

package main

import (
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestPurposeSeparation(t *testing.T) {
	plain := []byte("sample-only")
	data, err := seal(plain)
	if err != nil || string(data) == string(plain) {
		t.Fatal("seal")
	}
	v, err := unseal(data)
	if err != nil || string(v) != string(plain) {
		t.Fatal("open")
	}
	if _, err = protectLab(data, candidatePurpose, false); err == nil {
		t.Fatal("swapped purpose")
	}
	data[len(data)-1] ^= 1
	if _, err = unseal(data); err == nil {
		t.Fatal("tampered")
	}
}

func TestBindingAndExpiry(t *testing.T) {
	dir := t.TempDir()
	exe := filepath.Join(dir, "sample.exe")
	pending := filepath.Join(dir, "pending.dpapi")
	policy := filepath.Join(dir, "policy.json")
	store := func(path string, b []byte) {
		t.Helper()
		if os.WriteFile(path, b, 0600) != nil {
			t.Fatal("store")
		}
	}
	image := []byte("image")
	store(exe, image)
	const sample = "/ocfd-lab-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
	const good = `{"Email":"new@example.invalid","Secret":"synthetic","ProposedRoot":"` + sample + `","Authorized":false}`
	now := int64(1700000000)
	issue := func(payload string) string {
		t.Helper()
		encrypted, err := protectLab([]byte(payload), candidatePurpose, true)
		if err != nil {
			t.Fatal("seal fixture")
		}
		store(pending, encrypted)
		hash := func(b []byte) string { return fmt.Sprintf("%X", sha256.Sum256(b)) }
		rule := enrollmentPolicy{
			EmailHash: hash([]byte("excluded@example.invalid")), UserHash: hash([]byte("excluded")),
			Mount: "protected", Build: hash(image), Candidate: hash(encrypted), Expires: now + 1, Approved: true,
		}
		b, err := json.Marshal(rule)
		if err != nil {
			t.Fatal("rule")
		}
		store(policy, b)
		return string(b)
	}
	deny := func(at int64) {
		t.Helper()
		c, err := candidateAt(exe, dir, at)
		if err != candidateDenied || c.Email != "" || c.Password != "" || c.Root != "" {
			t.Fatal("accepted invalid input")
		}
	}
	signed := issue(good)
	c, err := candidateAt(exe, dir, now)
	if err != nil || c.Email != "new@example.invalid" || c.Password != "synthetic" || c.Root != sample || c.ProtectedAccount != sha256.Sum256([]byte("excluded")) || c.ProtectedMount != "protected" {
		t.Fatal("candidate")
	}
	deny(now + 1)
	deny(now - 86400)
	for _, bad := range []string{
		strings.Replace(signed, `"approved":true`, `"approved":false`, 1),
		strings.Replace(signed, `"approved":true`, `"approved":true,"Approved":true`, 1),
		strings.Replace(signed, `"build":"`, `"build":"x`, 1),
		strings.Replace(signed, `"userHash":"`, `"userHash":"x`, 1),
		strings.Replace(signed, `"emailHash":"`, `"emailHash":"x`, 1),
		strings.Replace(signed, "protected", "../protected", 1),
		strings.Replace(signed, `"expires":`, `"unexpected":`, 1),
	} {
		store(policy, []byte(bad))
		deny(now)
	}
	for _, bad := range []string{
		strings.Replace(good, "new@", "EXCLUDED@", 1),
		strings.Replace(good, "false", "true", 1),
		strings.Replace(good, "false", "null", 1),
		strings.Replace(good, sample, "/test", 1),
		strings.Replace(good, "synthetic", "", 1),
	} {
		issue(bad)
		deny(now)
	}
	issue(good)
	store(exe, []byte("other image"))
	deny(now)
	store(exe, image)
	store(pending, []byte("other candidate"))
	deny(now)
}

func TestBoundedLocalFiles(t *testing.T) {
	self, err := os.Executable()
	if err != nil {
		t.Fatal("test executable")
	}
	if _, err := readLabFile(self, 128<<20); err != nil {
		t.Fatal("executable verification")
	}
	dir := t.TempDir()
	file := filepath.Join(dir, "item")
	if os.WriteFile(file, []byte("synthetic"), 0600) != nil {
		t.Fatal("create")
	}
	for _, p := range []string{"", "relative", "\\\\host\\item", file + ":stream", file + ".", file + " ", dir, dir + "\\.\\item"} {
		if _, err := readLabFile(p, 1024); err == nil {
			t.Fatal("unsafe path")
		}
	}
	if _, err := readLabFile(file, 4); err == nil {
		t.Fatal("oversize")
	}
	if os.Link(file, filepath.Join(dir, "alias")) != nil {
		t.Fatal("fixture link")
	}
	if _, err := readLabFile(file, 1024); err == nil {
		t.Fatal("hard link")
	}
}
