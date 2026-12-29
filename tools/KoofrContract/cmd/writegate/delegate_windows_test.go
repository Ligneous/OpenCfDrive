//go:build windows && writelab

package main

import (
	"strings"
	"testing"
)

func TestSuballocationIsNotANewPool(t *testing.T) {
	a := observationGrant{Start: 100, Limit: 50, Binding: strings.Repeat("a", 32)}
	m := &meter22{count: 130, extension: &allowance24{}, increment: &increment26{}}
	p := allocation{Start: 130, Limit: 20, ReaderSid: "S-1-5-21-1000-2345-3210-1000", Binding: strings.Repeat("b", 32),
		Package: strings.Repeat("C", 64), LocalRoot: t.TempDir(), VolumeId: "12345678-0000000000000001", Address: "192.0.2.1"}
	if !p.allowed(a, m) {
		t.Fatal("valid sublease rejected")
	}
	for _, f := range []func(*allocation){
		func(p *allocation) { p.Start-- }, func(p *allocation) { p.Limit++ }, func(p *allocation) { p.Limit = 0 },
		func(p *allocation) { p.Address = "127.0.0.1" }, func(p *allocation) { p.Binding = a.Binding },
		func(p *allocation) { p.Package = "" }, func(p *allocation) { p.ReaderSid = "S-1-5-18" },
	} {
		q := p
		f(&q)
		if q.allowed(a, m) {
			t.Fatal("unbound sublease")
		}
	}
	p.Start = 9740
	m.count = 9740
	a.Start = 9740
	if p.allowed(a, m) {
		t.Fatal("spent recovery reserve")
	}
}
