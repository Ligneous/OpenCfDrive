//go:build writelab

package reservation

import (
	"context"
	"crypto/ed25519"
	"crypto/md5"
	"crypto/rand"
	"crypto/sha256"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"path/filepath"
	"strconv"
	"strings"
	"time"

	"example.org/koofrcontract/internal/writeprobe"
)

func markerItem(s scope) creation { return creation{false, s.Root + "/check/marker", "discard-1"} }

// An unrecognized success envelope never settles a mutation. A separate
// read-only invocation checks the exact pending request, complete bounded
// inventory, retained original and one matching trash entry. It cannot send.
func (a Initial) ObserveRemoval(ctx context.Context, tip, image Digest) error {
	return a.observeRemoval(ctx, tip, image, writeprobe.ObserveMarker)
}

func (a Initial) AuditRemoval(ctx context.Context, tip, image Digest) error {
	return a.observeRemoval(ctx, tip, image, nil)
}

func (a Initial) observeRemoval(ctx context.Context, tip, image Digest, observe markerView) error {
	d := a.Empty
	s := scope{Account: d.Account, Build: a.Build, Run: a.Binding, Mount: d.Mount, Root: a.Candidate.Root}
	genesis := record{Total: Budget{Headroom: 16 << 20}, Outcome: fmt.Sprintf("empty:%x", hash(s))}
	s.Build = image
	b := broker{Scope: s, Genesis: hash(genesis), Journal: filepath.Join(a.Directory, "journal"), Witness: filepath.Join(a.Directory, "witness")}
	h, n, err := b.head(Digest{})
	if err != nil || image == (Digest{}) || n != 20 || hash(h) != tip || h.Pending.Operation != "marker-delete" ||
		h.Pending.Target != markerItem(s).Target || h.Pending.After != 0 || h.Pending.Before != 9 || h.Pending.Body != sha256.Sum256(nil) ||
		h.Total != (Budget{Objects: 4, Bytes: 18, Uploaded: 54, Displaced: 54, Headroom: (16 << 20) - 54}) {
		return denied
	}
	g := markerGrant{s, h.Previous, h.Pending.Nonce, sha256.Sum256(nil), h.Pending.Version, d.Recovery, 2, markerItem(s).Target, fmt.Sprintf("%x", md5.Sum([]byte(markerItem(s).Payload))), h.Pending.Expiry}
	if hash(g) != h.Pending.Binding {
		return denied
	}
	var e writeprobe.Evidence
	var m writeprobe.Deletion
	if observe == nil {
		e, m, err = writeprobe.RemovalAudit(ctx, a.Candidate, s.Account, s.Mount, h.Pending.Expiry-60)
	} else {
		e, m, err = observe(ctx, a.Candidate, s.Account, s.Mount, 2)
	}
	if err != nil {
		return err
	}
	tree := initialTree(s)
	tree[2].Payload = "fixture-c"
	if ctx.Err() != nil || e.Account != s.Account || e.Mount != s.Mount || e.Recovery != d.Recovery || e.Tree == (Digest{}) || observe != nil && e.Tree != hash(tree[:]) || e.At > time.Now().Unix() || e.At < time.Now().Unix()-60 ||
		m.State != 2 || m.Current <= 0 || m.Stamp != 0 || m.Trash == (Digest{}) {
		return denied
	}
	observer, key, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return denied
	}
	defer clear(key)
	statement := struct {
		Pending Digest
		Seen    writeprobe.Evidence
		Marker  writeprobe.Deletion
	}{tip, e, m}
	proof := signed("observed-removal", statement)
	if !ed25519.Verify(observer, proof, ed25519.Sign(key, proof)) {
		return denied
	}
	kind := "observed-marker-removal"
	if observe == nil {
		kind = "observed-marker-absence-and-trash"
	}
	return b.advance(n, record{Previous: tip, Settled: hash(h.Pending), Total: h.Total, Outcome: fmt.Sprintf("%s:%x", kind, hash(statement))})
}

type markerView func(context.Context, writeprobe.Config, [32]byte, string, int) (writeprobe.Evidence, writeprobe.Deletion, error)

func (a Initial) Marker(ctx context.Context, build Digest) (Receipt, error) {
	return a.marker(ctx, build, writeprobe.ObserveMarker, fixedTransport())
}

type markerGrant struct {
	Scope                                  scope
	Previous, Nonce, Body, Prior, Recovery Digest
	Step                                   int
	Target, Condition                      string
	Expiry                                 int64
}

// Separate fixed three-request sequence. The versioned original never
// becomes a deletion target. The exact previous hash and timestamp, even for
// the intentional stale probe, are part of the grant.
func (a Initial) marker(ctx context.Context, build Digest, observe markerView, t http.RoundTripper) (Receipt, error) {
	return a.markerTrial(ctx, build, observe, t, nil)
}

func (a Initial) ReviewMarker(ctx context.Context, build Digest, r Refusal) (Receipt, error) {
	return a.markerTrial(ctx, build, writeprobe.ObserveMarker, fixedTransport(), &r)
}

func (a Initial) markerTrial(ctx context.Context, build Digest, observe markerView, t http.RoundTripper, review *Refusal) (Receipt, error) {
	var out Receipt
	c, d := a.Candidate, a.Empty
	old := scope{Account: d.Account, Build: a.Build, Run: a.Binding, Mount: d.Mount, Root: c.Root}
	if build == (Digest{}) || d.Account == (Digest{}) || d.Account == c.ProtectedAccount || c.ProtectedAccount == (Digest{}) || !mountID.MatchString(c.ProtectedMount) || !mountID.MatchString(d.Mount) || d.Mount == c.ProtectedMount || !name.MatchString(c.Root+"/check/original") || d.Recovery == (Digest{}) {
		return out, denied
	}
	genesis := record{Total: Budget{Headroom: 16 << 20}, Outcome: fmt.Sprintf("empty:%x", hash(old))}
	s := old
	s.Build = build
	issuer, signer, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return out, denied
	}
	defer clear(signer)
	observer, observerKey, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return out, denied
	}
	defer clear(observerKey)
	b := broker{Scope: s, Genesis: hash(genesis), Journal: filepath.Join(a.Directory, "journal"), Witness: filepath.Join(a.Directory, "witness"), Issuer: issuer, Observer: observer, MaxOperations: 10}
	h, n, err := b.head(Digest{})
	if review != nil {
		if err != nil || n != 18 || review.Status != 400 || review.Image == (Digest{}) || review.Head != hash(h) || h.Pending.Operation != "marker-delete" ||
			h.Pending.Target != markerItem(s).Target || h.Pending.After != 0 || h.Pending.Before != 9 || h.Pending.Body != sha256.Sum256(nil) ||
			h.Total != (Budget{Objects: 4, Bytes: 18, Uploaded: 54, Displaced: 45, Headroom: (16 << 20) - 45}) {
			return out, denied
		}
	} else if err != nil || n != 15 || h.Pending != (Plan{}) || h.Settled == (Digest{}) || !strings.HasPrefix(h.Outcome, "applied:") || h.Total != (Budget{Objects: 3, Bytes: 9, Uploaded: 45, Displaced: 36, Headroom: (16 << 20) - 36}) {
		return out, denied
	}
	tree := initialTree(s)
	tree[2].Payload = "fixture-c"
	item := markerItem(s)
	var stamp, current int64
	type view struct {
		Data   writeprobe.Evidence
		Marker writeprobe.Deletion
	}
	read := func(state int) (view, error) {
		e, m, err := observe(ctx, c, s.Account, s.Mount, state)
		if err != nil {
			return view{}, err
		}
		if ctx.Err() != nil || e.Account != s.Account || e.Mount != s.Mount || e.Recovery != d.Recovery || e.Tree != hash(tree[:]) || e.At > time.Now().Unix() || e.At < time.Now().Unix()-60 ||
			m.State != state || m.Current <= 0 || current != 0 && m.Current != current || state == 1 && (m.Stamp <= 0 || stamp != 0 && stamp != m.Stamp) || state != 1 && m.Stamp != 0 ||
			(m.Trash != (Digest{})) != (state == 2) {
			return view{}, denied
		}
		current = m.Current
		if state == 1 {
			stamp = m.Stamp
		}
		return view{e, m}, nil
	}
	state, first := 0, 0
	if review != nil {
		state, first = 1, 2
	}
	before, e := read(state)
	if e != nil {
		return out, e
	}
	if review != nil {
		// Bind a separately recorded, definitive HTTP refusal to this exact
		// stale-hash attempt. Compare every field of the fresh prior view
		// except its observation instant. Never resubmit that attempt.
		prior := before
		prior.Data.At = h.Pending.Expiry - 60
		previous := s
		previous.Build = review.Image
		oldGrant := markerGrant{previous, h.Previous, h.Pending.Nonce, sha256.Sum256(nil), hash(prior), d.Recovery, 1, item.Target, fmt.Sprintf("%x", md5.Sum([]byte("stale"))), h.Pending.Expiry}
		if prior.Data.At > before.Data.At || h.Pending.Version != hash(prior) || hash(oldGrant) != h.Pending.Binding {
			return out, denied
		}
		statement := struct {
			Review   Refusal
			Original markerGrant
			Fresh    view
		}{*review, oldGrant, before}
		message := signed("marker-rejection", statement)
		approval, proof := ed25519.Sign(signer, message), ed25519.Sign(observerKey, message)
		if !ed25519.Verify(issuer, message, approval) || !ed25519.Verify(observer, message, proof) {
			return out, denied
		}
		h = record{Previous: hash(h), Settled: hash(h.Pending), Total: h.Total, Outcome: fmt.Sprintf("reviewed-marker-400-unchanged:%x", hash(statement))}
		if b.advance(n, h) != nil {
			return out, denied
		}
		fmt.Println("stale HTTP rejection reviewed with unchanged independent evidence")
	}
	for step := first; step < 3; step++ {
		var nonce Digest
		if _, e = rand.Read(nonce[:]); e != nil {
			return out, denied
		}
		prior, idx, e := b.head(nonce)
		if e != nil || idx != 15+2*step || prior != h || h.Pending != (Plan{}) || idx/2 >= b.MaxOperations {
			return out, denied
		}
		grant := markerGrant{s, hash(h), nonce, item.digest(), hash(before), d.Recovery, step, item.Target, "create", before.Data.At + 60}
		budget := h.Total
		plan := Plan{Nonce: nonce, Version: hash(before), Target: item.Target, Expiry: grant.Expiry}
		if step == 0 {
			plan.Operation = "marker-create"
			plan.After = 9
			budget.Objects++
			budget.Bytes += 9
			budget.Uploaded += 9
		} else {
			plan.Operation = "marker-delete"
			plan.Before = 9
			budget.Displaced += 9
			budget.Headroom -= 9
			grant.Body = sha256.Sum256(nil)
			grant.Condition = fmt.Sprintf("%x", md5.Sum([]byte(item.Payload)))
			if step == 1 {
				grant.Condition = fmt.Sprintf("%x", md5.Sum([]byte("stale")))
			}
		}
		plan.Binding, plan.Body = hash(grant), grant.Body
		approval := ed25519.Sign(signer, signed("marker", grant))
		proof := ed25519.Sign(observerKey, signed("marker-prior", before))
		if !ed25519.Verify(issuer, signed("marker", grant), approval) || !ed25519.Verify(observer, signed("marker-prior", before), proof) ||
			budget.Objects > 20 || budget.Bytes > 16<<20 || budget.Uploaded > 128<<20 || budget.Displaced > 16<<20 || budget.Headroom <= 0 || time.Now().Unix() >= grant.Expiry || ctx.Err() != nil {
			return out, denied
		}
		pending := record{Previous: hash(h), Pending: plan, Total: budget}
		if b.advance(idx, pending) != nil || time.Now().Unix() >= grant.Expiry {
			return out, denied
		}
		out.Reserved++
		if step == 0 {
			out.Payload += 9
			if sendCreation(ctx, t, c, s, 3, item) != nil {
				return out, denied
			}
		} else if removeMarker(ctx, t, c, grant, stamp) != nil {
			return out, denied
		}
		state := 1
		if step == 2 {
			state = 2
		}
		final, e := read(state)
		if e != nil {
			return out, e
		}
		report := struct {
			Pending Digest
			Seen    view
		}{hash(pending), final}
		sig := ed25519.Sign(observerKey, signed("marker-after", report))
		tip, index, e := b.head(Digest{})
		if e != nil || index != idx+1 || pending != tip || !ed25519.Verify(observer, signed("marker-after", report), sig) {
			return out, denied
		}
		h = record{Previous: hash(pending), Settled: hash(plan), Total: budget, Outcome: fmt.Sprintf("marker-%d:%x", step, hash(report))}
		if b.advance(index, h) != nil {
			return out, denied
		}
		out.Verified++
		before = final
	}
	return out, nil
}

func removeMarker(ctx context.Context, t http.RoundTripper, c writeprobe.Config, g markerGrant, stamp int64) error {
	s := g.Scope
	if stamp <= 0 || !mountID.MatchString(s.Mount) || s.Mount == c.ProtectedMount || s.Account == c.ProtectedAccount || s.Root != c.Root ||
		!name.MatchString(c.Root+"/check/original") || g.Target != markerItem(s).Target || g.Body != sha256.Sum256(nil) || g.Step < 1 || g.Step > 2 {
		return denied
	}
	body := markerItem(s).Payload
	if g.Step == 1 {
		body = "stale"
	}
	if g.Condition != fmt.Sprintf("%x", md5.Sum([]byte(body))) {
		return denied
	}
	q := url.Values{"path": {g.Target}, "removeIfSize": {"9"}, "removeIfModified": {strconv.FormatInt(stamp, 10)}, "removeIfHash": {g.Condition}}
	route := "/api/v2/mounts/" + s.Mount + "/files/remove?" + q.Encode()
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	req, e := http.NewRequestWithContext(ctx, "DELETE", "https://app.koofr.net"+route, nil)
	if e != nil || req.URL.RequestURI() != route || ctx.Err() != nil {
		return denied
	}
	req.SetBasicAuth(c.Email, c.Password)
	req.Header.Set("User-Agent", "go koofrclient")
	req.Header.Set("Accept-Encoding", "identity")
	if c.Reserve(16384) != nil || ctx.Err() != nil || time.Now().Unix() >= g.Expiry {
		return denied
	}
	res, e := t.RoundTrip(req)
	if e != nil {
		return denied
	}
	defer res.Body.Close()
	fmt.Printf("conditional_remove_step=%d status=%d\n", g.Step, res.StatusCode)
	if res.Uncompressed || res.ContentLength >= 16384 || len(res.Trailer) != 0 {
		return denied
	}
	for _, k := range []string{"Location", "Content-Range", "Content-Encoding", "Trailer"} {
		if len(res.Header.Values(k)) != 0 {
			return denied
		}
	}
	raw, e := io.ReadAll(io.LimitReader(res.Body, 16384))
	if c.Record(int64(len(raw))) != nil || len(raw) >= 16384 || e != nil || len(res.Trailer) != 0 || ctx.Err() != nil || res.ContentLength >= 0 && res.ContentLength != int64(len(raw)) {
		return denied
	}
	if g.Step == 1 && (res.StatusCode == 409 || res.StatusCode == 412) {
		return nil
	}
	if g.Step == 2 && (res.StatusCode == 200 || res.StatusCode == 204) && (len(raw) == 0 || string(raw) == "{}") {
		return nil
	}
	return denied
}
