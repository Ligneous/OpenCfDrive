//go:build windows && writelab && managed33 && hosted33

package main

import (
	"context"
	"crypto/ed25519"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

func TestCollisionContinuity(t *testing.T) {
	for _, mode := range []string{"collision", "ambiguous", "both", "lost-pair", "changed-order"} {
		t.Run(mode, func(t *testing.T) {
			t.Setenv("COLLISION33", "yes")
			var posts, created atomic.Int32
			server := dispatchServer(t, mode, &posts, &created)
			defer server.Close()
			pub, key, _ := ed25519.GenerateKey(nil)
			f := dispatchFixture{Start: time.Now().Unix(), Public: pub, Certificate: server.Certificate().Raw, Address: server.Listener.Addr().String(), Dir: t.TempDir()}
			j, a, n, _ := f.create()
			m := j.meter
			if os.Mkdir(m.dir, 0700) != nil || m.reserve(16384) != nil || m.record(5) != nil {
				t.Fatal("seed")
			}
			var b binding33
			if json.Unmarshal(serviceRequest33(t, f.Address, f.Certificate), &b) != nil {
				t.Fatal("fixture")
			}
			peer := b
			if mode == "changed-order" {
				peer.Order.Data = []byte(strings.Repeat("X", 36))
				peer.Order.SHA256 = probe.Hash(peer.Order.Data)
			}
			d := deployment33{Until: f.Start + 280}
			ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
			defer cancel()
			l, r := net.Pipe()
			defer l.Close()
			defer r.Close()
			deadline, _ := ctx.Deadline()
			l.SetDeadline(deadline)
			r.SetDeadline(deadline)
			done := make(chan error, 1)
			go func() { defer r.Close(); done <- (recoveryPipe{r, r}).compete(ctx, peer, d, n, a.witness.build, pub) }()
			err := a.challenge(ctx, j, b, d, recoveryPipe{l, l}, key)
			l.Close()
			other := <-done
			if (err == nil) != (mode == "collision") || mode == "collision" && other != nil {
				t.Fatalf("outcome %v, %v, posts %d", err, other, posts.Load())
			}
			if m.count != 33 || m.pending != 0 || j.head.State != "challenge-held" {
				t.Fatal("reservation")
			}
			if mode == "changed-order" && posts.Load() != 0 || mode != "changed-order" && posts.Load() != 2 {
				t.Fatal("posts")
			}
			fresh, auth, _, _ := f.create()
			if fresh.meter.load() != nil || fresh.meter.count != 33 {
				t.Fatal("prefix")
			}
			if auth.challenge(ctx, fresh, b, d, recoveryPipe{}, key) == nil {
				t.Fatal("replay")
			}
			raw, e := readLabFile(filepath.Join(f.Dir, "isolate-"+b.Held.Challenge+".result"), 8192)
			var result collisionResult
			if e != nil || json.Unmarshal(raw, &result) != nil || mode != "collision" && result.State != "unknown" {
				t.Fatal("audit")
			}
		})
	}
}
