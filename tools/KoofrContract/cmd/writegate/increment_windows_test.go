//go:build windows && writelab

package main

import "testing"

func TestIncrementDoesNotRebaseOrReissue(t *testing.T) {
	m := meter22{dir: t.TempDir(), valid: func() bool { return true }}
	if m.reserve(16384) != nil || m.record(23) != nil {
		t.Fatal("base")
	}
	a := allowance24{Count: 1, Total: 23, Traffic: m.parent}
	if m.reserve(500) != nil || m.record(200) != nil {
		t.Fatal("append")
	}
	v := increment26{Parent: digest(a), Count: 2, Content: 200, Total: 223, Traffic: m.parent}
	fresh := func() *meter22 { return &meter22{dir: m.dir, extension: &a, increment: &v} }
	c := fresh()
	if c.load() != nil || c.count != 2 || c.content != 200 || c.total != 223 ||
		c.maxTotal() != 23+(512<<20) || c.maxContent() != 256<<20 || c.maxChanges() != 200 ||
		c.maxFile() != 32<<20 || c.maxRequests() != 10240 {
		t.Fatal("inherited consumption")
	}
	c.count = 10240
	if c.fits(1) {
		t.Fatal("overflow")
	}
	v.Content--
	if fresh().load() == nil {
		t.Fatal("counter rewrite")
	}
	v.Content++
	v.Count++
	if fresh().load() == nil {
		t.Fatal("rollback")
	}
}
