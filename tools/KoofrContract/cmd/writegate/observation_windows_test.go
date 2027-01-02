//go:build windows && writelab && managed33 && hosted33 && !metadata28 && !delegate29 && !held28

package main

import (
	"context"
	"encoding/json"
	probe "example.org/koofrcontract/internal/writeprobe"
	"sync/atomic"
	"testing"
	"time"
)

func TestObservation35(t *testing.T) {
	t.Setenv("COLLISION33", "yes")
	for _, scenario := range []string{"isolated", "missing", "revoked", "wrong-account", "changed", "extra-member"} {
		t.Run(scenario, func(t *testing.T) {
			var posts, created atomic.Int32
			server := dispatchServer(t, "collision", &posts, &created)
			defer server.Close()
			if scenario != "missing" {
				created.Store(1)
			}
			f := dispatchFixture{Start: time.Now().Unix(), Certificate: server.Certificate().Raw, Address: server.Listener.Addr().String()}
			j, _, n, _ := f.create()
			var b binding33
			if json.Unmarshal(serviceRequest33(t, f.Address, f.Certificate), &b) != nil {
				t.Fatal("request")
			}
			pair, ok := b.pair()
			if !ok {
				t.Fatal("pair")
			}
			if scenario == "wrong-account" {
				n.Account = digest("other")
			}
			if scenario == "changed" {
				pair[0].Data[0] = 'C'
				pair[0].SHA256 = probe.Hash(pair[0].Data)
			}
			if scenario == "extra-member" {
				j.head.Members["extra.md"] = probe.Member{Path: "extra.md"}
			}
			var r readResult35
			r.install(&n.Config, func() bool { return scenario != "revoked" || r.Calls < 4 })
			lane, e := n.ObservePair(context.Background(), j.head.Members, b.Held.Current, pair)
			r.Observed = e == nil
			r.Lane = lane
			if (scenario == "isolated") != r.valid() || posts.Load() != 0 || r.Calls > 9 || r.Observed && (lane != 0 || n.Config.Reserve(16384) == nil) {
				t.Fatalf("read scope %+v", r)
			}
			m := j.meter
			m.dir = t.TempDir()
			if reserveObservation35(m) != nil || m.count != 9 || m.total != 8*16384+37 || m.content != 37 {
				t.Fatal("read reservation")
			}
			m.count = m.maxRequests() - 508
			if reserveObservation35(m) == nil {
				t.Fatal("reserve floor")
			}
		})
	}
}
