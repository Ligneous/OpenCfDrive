//go:build phasea

package main

import "testing"

func TestReadOnlyGrant(t *testing.T) {
	s := sample()
	check := func() string { return "READ " + s.seal() }
	if !authorized(s, check) || authorized(s, func() string { return "" }) {
		t.Fatal("grant check")
	}
	for _, key := range []string{"user", "mount", "kind", "folder", "action"} {
		x := s
		switch key {
		case "user":
			x.user += "2"
		case "mount":
			x.mount += "2"
		case "kind":
			x.kind += "2"
		case "folder":
			x.folder = x.folder[:len(x.folder)-1] + "f"
		case "action":
			x.action = "delete"
		}
		if authorized(x, check) {
			t.Fatal("scope substitution")
		}
	}
	for _, op := range []string{"delete", "replace", "nonempty", "empty", "deny-replace", "deny-delete"} {
		x := s
		x.action = op
		if x.valid() {
			t.Fatal("mutation enabled")
		}
	}
}
