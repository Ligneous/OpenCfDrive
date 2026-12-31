//go:build windows && writelab && !metadata28 && !held28 && !delegate29

package main

import (
	"context"
	"crypto/ed25519"
	"encoding/json"
	"io"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

// Only connected, inherited handles. No listener, reconnect, secret,
// destination URL, local file name or witness path in either direction.
type recoveryPipe struct {
	In  io.Reader
	Out io.Writer
}
type dispatchOrder struct {
	Grant    recoveryEnvelope
	Request  probe.LibraryRequest
	Held     probe.Member
	Manifest probe.Catalog
}
type dispatchEvent struct {
	Step     int
	Kind     string
	Amount   int64
	Receipt  probe.PostEvidence
	Observed probe.Catalog
	Content  []byte
}
type dispatchAck struct {
	Step     int
	Envelope [32]byte
}

// The network process receives a pinned verification key and build identity
// from its own protected installation, never from the incoming order.
func (p recoveryPipe) transmit(ctx context.Context, network probe.Recovery, signer ed25519.PublicKey, build, condition [32]byte) error {
	decoder := json.NewDecoder(io.LimitReader(p.In, 3<<20))
	encoder := json.NewEncoder(p.Out)
	var o dispatchOrder
	if decoder.Decode(&o) != nil {
		return candidateDenied
	}
	signature := o.Grant.signed()
	plan := o.Grant.Proposal.Plan
	r := o.Request
	if len(signer) != ed25519.PublicKeySize || !ed25519.Verify(signer, signature[:], o.Grant.Signature) ||
		digest(o.Manifest) != o.Grant.Manifest || build != plan.Build || condition != o.Grant.Condition || condition == ([32]byte{}) ||
		o.Grant.Account != network.Account || o.Grant.Scope != digest([]string{network.Mount, network.Config.Root + "/library23", network.Config.Email}) ||
		plan.Review.Proposal != r.ID || plan.Review.Target != r.Path || plan.Review.Hash != probe.Hash(r.Data) ||
		plan.Review.Path != o.Held.Path || plan.Review.Current != o.Held.SHA256 || plan.Kind != "create" || plan.Expected != "absent" ||
		plan.Mutations != 1 || plan.Requests != 16 || plan.Upload != len(r.Data) || plan.Until-plan.Issued > 900 ||
		time.Now().Unix() < plan.Issued || time.Now().Unix() >= plan.Until {
		return candidateDenied
	}
	ctx, cancel := context.WithDeadline(ctx, time.Unix(plan.Until, 0))
	defer cancel()
	seq := 0
	exchange := func(e dispatchEvent) error {
		seq++
		e.Step = seq
		var ack dispatchAck
		if ctx.Err() != nil || encoder.Encode(e) != nil || decoder.Decode(&ack) != nil || ack.Step != seq || ack.Envelope != signature || ctx.Err() != nil {
			return candidateDenied
		}
		return nil
	}
	network.Config.Reserve = func(n int64) error { return exchange(dispatchEvent{Kind: "reserve", Amount: n}) }
	network.Config.Record = func(n int64) error { return exchange(dispatchEvent{Kind: "charge", Amount: n}) }
	rows, body, err := network.Create(ctx, o.Manifest, o.Held, r, func() error { return exchange(dispatchEvent{Kind: "dispatch"}) },
		func(e probe.PostEvidence) error { return exchange(dispatchEvent{Kind: "response", Receipt: e}) })
	if err != nil {
		return candidateDenied
	}
	return encoder.Encode(dispatchEvent{Step: seq + 1, Kind: "observed", Observed: rows, Content: body})
}

func (p recoveryPipe) authorize(ctx context.Context, o dispatchOrder, reserve, charge func(int64) error, send func() error, record func(probe.PostEvidence) error) (probe.Catalog, []byte, error) {
	enc := json.NewEncoder(p.Out)
	dec := json.NewDecoder(io.LimitReader(p.In, 3<<20))
	if enc.Encode(o) != nil {
		return nil, nil, candidateDenied
	}
	for seq := 1; seq <= 36; seq++ {
		var e dispatchEvent
		if dec.Decode(&e) != nil || e.Step != seq || ctx.Err() != nil {
			return nil, nil, candidateDenied
		}
		var err error
		switch e.Kind {
		case "reserve":
			err = reserve(e.Amount)
		case "charge":
			err = charge(e.Amount)
		case "dispatch":
			err = send()
		case "response":
			err = record(e.Receipt)
		case "observed":
			if seq == 36 {
				return e.Observed, e.Content, nil
			}
			return nil, nil, candidateDenied
		default:
			return nil, nil, candidateDenied
		}
		if err != nil || enc.Encode(dispatchAck{seq, o.Grant.signed()}) != nil {
			return nil, nil, candidateDenied
		}
	}
	return nil, nil, candidateDenied
}
