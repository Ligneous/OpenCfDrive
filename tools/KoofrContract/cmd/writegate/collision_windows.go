//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"io"
	"maps"
	"strings"
	"sync"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// One indivisible experiment. Neither component is a sealedProposal. The
// signature cannot be presented to the ordinary single-create receiver.
type collisionOrder struct {
	Protocol                 string
	Policy, Manifest, Limits [32]byte
	Plans                    [2]quarantinePlan
	Catalog                  probe.Catalog
	Signature                []byte
}

func (o collisionOrder) key() [32]byte { o.Signature = nil; return digest(o) }

type collisionEvent struct {
	Lane  int
	Event dispatchEvent
}
type collisionResult struct {
	Reservation     recoveryReservation
	State           string
	Sent            bool
	Calls, Received int
	Status          [2]int
	Winner          int
}

func (b binding33) pair() ([2]probe.LibraryRequest, bool) {
	var empty [2]probe.LibraryRequest
	if b.Second == nil {
		return empty, false
	}
	r, s := b.Order, *b.Second
	if r.Kind != "create" || s.Kind != "create" || r.Prior != nil || s.Prior != nil || r.Path != s.Path || strings.Contains(r.Path, "/") ||
		!probe.SafeRelative(r.Path) || r.ID == s.ID || !validOperation(r.ID) || !validOperation(s.ID) || r.SHA256 == s.SHA256 ||
		len(r.Data) != 36 || len(s.Data) != 36 || probe.Hash(r.Data) != r.SHA256 || probe.Hash(s.Data) != s.SHA256 {
		return empty, false
	}
	return [2]probe.LibraryRequest{r, s}, true
}

func (a recoveryAuthority) challenge(ctx context.Context, j *libraryJournal, b binding33, d deployment33, pipe recoveryPipe, key ed25519.PrivateKey) error {
	w, m := a.witness, j.meter
	pair, ok := b.pair()
	budget := j.head.Budget
	if !ok || m == nil || m.pending != 0 || m.extension == nil || m.increment == nil || m.count != w.requests || m.parent != w.traffic ||
		m.count+32 > m.maxRequests()-500 || j.head.Changes+2 > m.maxChanges() || budget.Uploaded > (512<<20)-72 ||
		budget.Displaced > (64<<20)-36 || budget.Objects > 98 || len(j.head.Members) > 98 || budget.Bytes > (128<<20)-72 || budget.Headroom < 72 ||
		m.maxContent()-m.content < 74 || m.maxTotal()-m.total < 30*16384+74 || d.Until > m.extension.Until {
		return candidateDenied
	}
	active := func() bool {
		return ctx.Err() == nil && time.Now().Unix() >= b.Issued && time.Now().Unix() < d.Until && !a.revoked() && m.valid() && digest(j.head) == w.history
	}
	o := collisionOrder{Protocol: "disposable-collision-v1", Policy: w.build, Catalog: j.head.Members, Manifest: digest(j.head.Members), Limits: m.limitsDigest()}
	for i, r := range pair {
		plan, e := w.candidate(j, b.First, b.Current, o.Catalog, r, b.Issued, d.Until)
		if e != nil {
			return candidateDenied
		}
		o.Plans[i] = plan
	}
	id := o.Plans[0].Review.Incident
	hash := o.key()
	o.Signature = ed25519.Sign(key, hash[:])
	if !active() || !a.clean(j, recoveryEnvelope{Proposal: sealedProposal{Plan: o.Plans[0]}}) || w.append(id, "reserved", o) != nil {
		return candidateDenied
	}
	// Burn both opportunities before exposing the signed order to the sender.
	// A torn prefix is permanently spent, even if no POST was attempted.
	for i := 0; i < 32; i++ {
		limit := 16384
		if i >= 30 {
			limit = 37
		}
		if !active() || m.reserve(int64(limit)) != nil || m.append(-2) != nil || !m.consume(limit) {
			return candidateDenied
		}
	}
	res := collisionResult{State: "unknown", Winner: -1, Reservation: recoveryReservation{hash, w.traffic, m.parent, w.requests, 32, j.head.Changes + 2, 72}}
	if w.append(id, "charged", res.Reservation) != nil {
		return candidateDenied
	}
	err := func() error {
		enc := json.NewEncoder(pipe.Out)
		dec := json.NewDecoder(io.LimitReader(pipe.In, 2<<20))
		if !active() || enc.Encode(o) != nil {
			return candidateDenied
		}
		var calls, pending [2]int
		var bodies [2]bool
		for step := 1; step <= 70; step++ {
			var msg collisionEvent
			if dec.Decode(&msg) != nil || !active() || msg.Event.Step != step || msg.Lane < 0 || msg.Lane > 1 {
				return candidateDenied
			}
			i, e := msg.Lane, msg.Event
			switch e.Kind {
			case "reserve":
				if pending[i] != 0 || calls[i] >= 16 {
					return candidateDenied
				}
				next := calls[i] + 1
				if next == 7 && !res.Sent || next > 7 && (!bodies[0] || !bodies[1] || !oneConflict(res.Status, i)) {
					return candidateDenied
				}
				if next == 15 && e.Amount != 37 || next != 15 && e.Amount != 16384 {
					return candidateDenied
				}
				calls[i]++
				res.Calls++
				pending[i] = int(e.Amount)
			case "charge":
				if pending[i] == 0 || e.Amount < 0 || e.Amount > int64(pending[i]) {
					return candidateDenied
				}
				pending[i] = 0
				res.Received += int(e.Amount)
			case "dispatch":
				if res.Sent || calls != [2]int{6, 6} || pending != [2]int{} || w.append(id, "dispatch", res.Reservation) != nil {
					return candidateDenied
				}
				res.Sent = true
			case "response":
				ev := e.Receipt
				if !res.Sent || calls[i] != 7 || pending[i] != 16384 || bodies[i] || ev.Code < 100 || ev.Code > 599 {
					return candidateDenied
				}
				if res.Status[i] == 0 {
					if ev.Complete || len(ev.Payload) != 0 || ev.Bytes != 0 || w.append(id, fmt.Sprintf("headers-%d", i), ev) != nil {
						return candidateDenied
					}
					res.Status[i] = ev.Code
				} else {
					if res.Status[i] != ev.Code || len(ev.Payload) != ev.Bytes || ev.Bytes > 16384 || ev.Body != sha256.Sum256(ev.Payload) {
						return candidateDenied
					}
					sealed, err := protectLab(append([]byte{1}, ev.Payload...), receiptPurpose+id+pair[i].ID, true)
					ev.Payload = nil
					if err != nil || w.append(id, fmt.Sprintf("body-%d", i), protectedReply{ev, sealed}) != nil || !ev.Complete {
						return candidateDenied
					}
					bodies[i] = true
				}
			case "observed":
				if res.Calls != 23 || calls[i] != 16 || calls[1-i] != 7 || pending != [2]int{} || !oneConflict(res.Status, i) || !bytes.Equal(pair[i].Data, e.Content) {
					return candidateDenied
				}
				expected := probe.Catalog{}
				for k, v := range o.Catalog {
					if !strings.Contains(k, "/") {
						expected[k] = v
					}
				}
				target := pair[i].Target()
				target.Modified = e.Observed[target.Path].Modified
				expected[target.Path] = target
				if target.Modified <= 0 || !maps.Equal(expected, e.Observed) || w.append(id, "observation", e.Observed) != nil {
					return candidateDenied
				}
				res.Winner = i
				res.State = "one-create-one-conflict-observed"
				return nil
			default:
				return candidateDenied
			}
			if enc.Encode(dispatchAck{step, hash}) != nil {
				return candidateDenied
			}
		}
		return candidateDenied
	}()
	if w.append(id, "result", res) != nil || err != nil {
		return candidateDenied
	}
	return nil
}

func oneConflict(status [2]int, i int) bool {
	return (status[i] == 200 || status[i] == 201) && status[1-i] == 409
}

func (p recoveryPipe) compete(ctx context.Context, b binding33, d deployment33, n probe.Recovery, policy [32]byte, pub ed25519.PublicKey) error {
	pair, ok := b.pair()
	var o collisionOrder
	dec := json.NewDecoder(io.LimitReader(p.In, 2<<20))
	if !ok || dec.Decode(&o) != nil || o.Protocol != "disposable-collision-v1" || o.Policy != policy || o.Manifest != digest(o.Catalog) {
		return candidateDenied
	}
	hash := o.key()
	if !ed25519.Verify(pub, hash[:], o.Signature) {
		return candidateDenied
	}
	for i, plan := range o.Plans {
		if plan.Build != policy || plan.Until != d.Until || plan.Issued != b.Issued || plan.Kind != "create" || plan.Expected != "absent" ||
			plan.Review.Target != pair[i].Path || plan.Review.Hash != pair[i].SHA256 || plan.Review.Proposal != pair[i].ID ||
			plan.Review.Incident != b.Held.Challenge || plan.Review.Path != b.Held.Current.Path || plan.Review.Current != b.Held.Current.SHA256 ||
			plan.Requests != 16 || plan.Mutations != 1 || plan.Upload != 36 || !pair[i].Validate(o.Catalog, true) {
			return candidateDenied
		}
	}
	ctx, cancel := context.WithDeadline(ctx, time.Unix(d.Until, 0))
	defer cancel()
	enc := json.NewEncoder(p.Out)
	var mu sync.Mutex
	step := 0
	exchange := func(i int, e dispatchEvent, final bool) error {
		mu.Lock()
		defer mu.Unlock()
		step++
		e.Step = step
		if ctx.Err() != nil || enc.Encode(collisionEvent{i, e}) != nil {
			return candidateDenied
		}
		if final {
			return nil
		}
		var ack dispatchAck
		if dec.Decode(&ack) != nil || ack.Step != step || ack.Envelope != hash {
			return candidateDenied
		}
		return nil
	}
	// Synchronize before dispatch and again before independent observation.
	// A single ambiguous failure stops both lanes without a second attempt.
	ready := make(chan struct{}, 2)
	sent := make(chan struct{})
	bodies := make(chan int, 2)
	verify := make(chan struct{})
	wait := func(ch chan struct{}) error {
		select {
		case <-ctx.Done():
			return candidateDenied
		case <-ch:
			return nil
		}
	}
	type observation struct {
		i    int
		top  probe.Catalog
		data []byte
		err  error
	}
	done := make(chan observation, 2)
	for i, r := range pair {
		go func(i int, r probe.LibraryRequest) {
			client := n
			client.Config.Reserve = func(amount int64) error { return exchange(i, dispatchEvent{Kind: "reserve", Amount: amount}, false) }
			client.Config.Record = func(amount int64) error { return exchange(i, dispatchEvent{Kind: "charge", Amount: amount}, false) }
			top, data, err := client.Create(ctx, o.Catalog, b.Held.Current, r, func() error { ready <- struct{}{}; return wait(sent) }, func(ev probe.PostEvidence) error {
				if exchange(i, dispatchEvent{Kind: "response", Receipt: ev}, false) != nil {
					return candidateDenied
				}
				if ev.Complete {
					bodies <- i
					return wait(verify)
				}
				return nil
			})
			done <- observation{i, top, data, err}
		}(i, r)
	}
	for k := 0; k < 2; k++ {
		select {
		case <-ready:
		case <-done:
			return candidateDenied
		case <-ctx.Done():
			return candidateDenied
		}
	}
	if exchange(0, dispatchEvent{Kind: "dispatch"}, false) != nil {
		return candidateDenied
	}
	close(sent)
	for k := 0; k < 2; k++ {
		select {
		case <-bodies:
		case <-done:
			return candidateDenied
		case <-ctx.Done():
			return candidateDenied
		}
	}
	close(verify)
	var winner *observation
	for k := 0; k < 2; k++ {
		select {
		case v := <-done:
			if v.err == nil {
				if winner != nil {
					return candidateDenied
				}
				winner = &v
			}
		case <-ctx.Done():
			return candidateDenied
		}
	}
	if winner == nil {
		return candidateDenied
	}
	return exchange(winner.i, dispatchEvent{Kind: "observed", Observed: winner.top, Content: winner.data}, true)
}
