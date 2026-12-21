//go:build windows && writelab

package main

import (
	"context"
	"strings"
	"testing"
)

func TestFixedProposal(t *testing.T) {
	n := strings.Repeat("a", 64)
	for _, s := range []string{"", n + " fixture-c", n + " fixture-b", n + " fixture-c\n", strings.Repeat("b", 64) + " fixture-c", n + " ../other"} {
		b, e := proposal(context.Background(), strings.NewReader(s), n)
		if (e == nil) != (s == n+" fixture-c") || e == nil && string(b) != "fixture-c" {
			t.Fatal("proposal scope")
		}
	}
}
