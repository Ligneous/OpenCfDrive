//go:build writelab

package reservation

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/md5"
	"crypto/rand"
	"crypto/sha256"
	"example.org/koofrcontract/internal/writeprobe"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

type viewOriginal func(context.Context, writeprobe.Config, [32]byte, string, bool) (writeprobe.Evidence, int64, error)

func (a Initial) Challenge(ctx context.Context, build Digest) (Receipt, error) {
	return a.challenge(ctx, build, writeprobe.ObserveOriginal, fixedTransport())
}

// A separately reviewed HTTP rejection is a statement about one exact
// journal tip, not authority to reissue the original creation. Bind the
// reviewed executable and independently reconstruct the original permit.
type Refusal struct {
	Head, Image Digest
	Status      int
}

func (a Initial) Conditions(ctx context.Context, build Digest, r Refusal) (Receipt, error) {
	return a.next(ctx, build, writeprobe.ObserveOriginal, fixedTransport(), &r)
}

// A fresh build may continue only the same sealed candidate and original
// dual ledger. A partially attempted sequence never starts again.
func (a Initial) challenge(ctx context.Context, build Digest, observe viewOriginal, t http.RoundTripper) (Receipt, error) {
	return a.next(ctx, build, observe, t, nil)
}

func (a Initial) next(ctx context.Context, build Digest, observe viewOriginal, t http.RoundTripper, review *Refusal) (Receipt, error) {
	return a.runSteps(ctx, build, observe, t, review, nil)
}

type Proposal func(context.Context, Digest) ([]byte, error)

func (a Initial) VerifyHistory(ctx context.Context) error {
	d := a.Empty
	old := scope{Account: d.Account, Build: a.Build, Run: a.Binding, Mount: d.Mount, Root: a.Candidate.Root}
	genesis := record{Total: Budget{Headroom: 16 << 20}, Outcome: fmt.Sprintf("empty:%x", hash(old))}
	b := broker{Journal: filepath.Join(a.Directory, "journal"), Witness: filepath.Join(a.Directory, "witness"), Scope: old, Genesis: hash(genesis)}
	tip, n, err := b.head(Digest{})
	if err != nil || n != 15 || tip.Pending != (Plan{}) || !strings.HasPrefix(tip.Outcome, "applied:") || tip.Total != (Budget{Objects: 3, Bytes: 9, Uploaded: 45, Displaced: 36, Headroom: (16 << 20) - 36}) {
		return denied
	}
	e, ms, h, err := writeprobe.History(ctx, a.Candidate, d.Account, d.Mount)
	if err != nil {
		return err
	}
	if ms <= 0 || e.Recovery != d.Recovery || h == (Digest{}) {
		return denied
	}
	return appendHistory(a.Directory, hash(tip), h, ms)
}

func appendHistory(dir string, head, history Digest, modified int64) error {
	f, e := os.OpenFile(filepath.Join(dir, "history.proof"), os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
	if e != nil {
		return denied
	}
	_, e = fmt.Fprintf(f, "%x:%x:%d", head, history, modified)
	if e == nil {
		e = f.Sync()
	}
	if f.Close() != nil || e != nil {
		return denied
	}
	return nil
}

func (a Initial) Scheduled(ctx context.Context, build Digest, offer Proposal) (Receipt, error) {
	if offer == nil {
		return Receipt{}, denied
	}
	return a.runSteps(ctx, build, writeprobe.ObserveEdit, fixedTransport(), nil, offer)
}

func (a Initial) runSteps(ctx context.Context, build Digest, observe viewOriginal, t http.RoundTripper, review *Refusal, offer Proposal) (Receipt, error) {
	var result Receipt
	c, d := a.Candidate, a.Empty
	old := scope{Account: d.Account, Build: a.Build, Run: a.Binding, Mount: d.Mount, Root: c.Root}
	tree := initialTree(old)
	if build == (Digest{}) || old.Account == c.ProtectedAccount || old.Mount == c.ProtectedMount ||
		!name.MatchString(tree[2].Target) || !mountID.MatchString(old.Mount) || d.Recovery == ([32]byte{}) {
		return result, denied
	}
	genesis := record{Total: Budget{Headroom: 16 << 20}, Outcome: fmt.Sprintf("empty:%x", hash(old))}
	s := old
	s.Build = build
	k, issuer, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return result, denied
	}
	defer clear(issuer)
	v, witness, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return result, denied
	}
	defer clear(witness)
	b := broker{Journal: filepath.Join(a.Directory, "journal"), Witness: filepath.Join(a.Directory, "witness"), Scope: s, Genesis: hash(genesis), MaxOperations: 6, Issuer: k, Observer: v}
	if offer != nil {
		b.MaxOperations = 7
	}
	x := smallExperiment{Gate: b, ProtectedAccount: c.ProtectedAccount, ProtectedMount: c.ProtectedMount}
	head, n, e := b.head(Digest{})
	if e != nil {
		return result, denied
	}
	if offer != nil {
		if review != nil || n != 13 || head.Pending != (Plan{}) || head.Settled == (Digest{}) || !strings.HasPrefix(head.Outcome, "applied:") ||
			head.Total != (Budget{Objects: 3, Bytes: 9, Uploaded: 36, Displaced: 27, Headroom: (16 << 20) - 27}) {
			return result, denied
		}
		tree[2].Payload = "fixture-b"
	} else if review == nil {
		if n != 7 || head.Pending != (Plan{}) || head.Total != (Budget{Objects: 3, Bytes: 9, Uploaded: 9, Headroom: 16 << 20}) ||
			head.Outcome != fmt.Sprintf("provisioned-3:%x", d.Recovery) {
			return result, denied
		}
	} else if n != 8 || review.Head != hash(head) || review.Status != 400 || review.Image == (Digest{}) ||
		head.Total != (Budget{Objects: 3, Bytes: 9, Uploaded: 18, Displaced: 9, Headroom: (16 << 20) - 9}) ||
		head.Pending.Operation != "replace" || head.Pending.Target != tree[2].Target || head.Pending.After != 9 || head.Pending.Before != 9 {
		return result, denied
	}
	read := func(replaced bool) (writeprobe.Evidence, int64, error) {
		data, ms, e := observe(ctx, c, s.Account, s.Mount, replaced)
		if e != nil {
			return data, 0, e
		}
		if data.Mount != s.Mount || data.Account != s.Account || data.Recovery != d.Recovery || ms <= 0 || ctx.Err() != nil {
			return data, 0, denied
		}
		return data, ms, nil
	}
	before, ms, e := read(false)
	if e != nil {
		return result, e
	}
	if before.Tree != hash(tree[:]) {
		return result, denied
	}
	next := tree
	next[2].Payload = "fixture-b"
	// Versions here commits only to the independently read live body. No
	// information about older versions is inferred. Only the fixed test
	// account with empty trash and a retained known original is eligible.
	makeSnapshot := func(view writeprobe.Evidence, body string) snapshot {
		return snapshot{view.Tree, sha256.Sum256([]byte(body)), view.Recovery}
	}
	first := 0
	if review != nil {
		priorScope := s
		priorScope.Build = review.Image
		oldVersion := version{fmt.Sprintf("%x", md5.Sum([]byte(tree[2].Payload))), 9, ms}
		oldPermit := permit{OperationCap: 6, Scope: priorScope, Previous: head.Previous, Nonce: head.Pending.Nonce, Body: next[2].digest(), Operation: "replace",
			Source: tree[2].Target, Target: tree[2].Target, Old: oldVersion, Bytes: 9, Expiry: head.Pending.Expiry,
			Before: makeSnapshot(before, tree[2].Payload), After: snapshot{hash(next[:]), next[2].digest(), d.Recovery}}
		if hash(oldPermit) != head.Pending.Binding || head.Pending.Version != hash(oldVersion) || head.Pending.Body != oldPermit.Body ||
			before.At < time.Now().Unix()-60 || before.At > time.Now().Unix() {
			return result, denied
		}
		reviewed := struct {
			Refusal  Refusal
			Original permit
			Observed writeprobe.Evidence
		}{*review, oldPermit, before}
		// A new signed review, not a reconstruction of a lost signature.
		stmt := signed("observed-http-refusal", reviewed)
		sig, proof := ed25519.Sign(issuer, stmt), ed25519.Sign(witness, stmt)
		if !ed25519.Verify(k, stmt, sig) || !ed25519.Verify(v, stmt, proof) {
			return result, denied
		}
		if b.advance(n, record{Previous: hash(head), Settled: hash(head.Pending), Total: head.Total, Outcome: fmt.Sprintf("reviewed-http-400-unchanged:%x", hash(reviewed))}) != nil {
			return result, denied
		}
		head, n, e = b.head(Digest{})
		if e != nil || n != 9 || head.Pending != (Plan{}) {
			return result, denied
		}
		fmt.Println("reviewed prior HTTP rejection against unchanged version; original operation not repeated")
		first = 1
	}
	end := 3
	if offer != nil {
		first, end = 3, 4
		next[2].Payload = "fixture-c"
	}
	for step := first; step < end; step++ {
		var nonce Digest
		if _, err := rand.Read(nonce[:]); err != nil {
			return result, denied
		}
		data := []byte(next[2].Payload)
		if offer != nil {
			body, err := offer(ctx, nonce)
			if err != nil || !bytes.Equal(body, data) || ctx.Err() != nil {
				return result, denied
			}
			data = bytes.Clone(body)
		}
		p := permit{OperationCap: b.MaxOperations, Scope: s, Previous: hash(head), Nonce: nonce, Body: sha256.Sum256(data), Operation: "replace", Source: tree[2].Target, Target: tree[2].Target,
			Old: version{fmt.Sprintf("%x", md5.Sum([]byte(tree[2].Payload))), 9, ms}, Bytes: 9, Expiry: before.At + 60,
			Before: makeSnapshot(before, tree[2].Payload), After: snapshot{hash(next[:]), sha256.Sum256(data), d.Recovery}}
		sig := ed25519.Sign(issuer, signed("permit", p))
		o := observation{Permit: hash(p), Head: p.Previous, Observed: p.Before, Old: p.Old, At: before.At, Headroom: head.Total.Headroom, State: "ready"}
		var status int
		send := func(granted permit, body []byte) error {
			prior, idx, e := b.head(Digest{})
			if e != nil || idx != 8+2*step || prior.Pending.Binding != hash(granted) || granted != p || !bytes.Equal(body, data) {
				return denied
			}
			result.Reserved++
			result.Payload += 9
			status, e = tryPut(ctx, c, granted, step, body, t)
			fmt.Printf("probe=%d response_status=%d\n", step+1, status)
			return e
		}
		if x.dispatch(p, sig, o, ed25519.Sign(witness, signed("observation", o)), data, send) != nil {
			return result, denied
		}
		// Check actual state even for an unexpected success, then stop. A
		// transport failure leaves the request pending without dispatching again.
		after, stamp, e := read(step >= 2)
		if e != nil {
			return result, e
		}
		pending, _, e := b.head(Digest{})
		if e != nil {
			return result, denied
		}
		o.Head = hash(pending)
		o.At = after.At
		o.Final = true
		o.State = "refused"
		o.Observed = makeSnapshot(after, tree[2].Payload)
		if step >= 2 {
			if status != 200 && status != 201 {
				return result, denied
			}
			o.State = "applied"
			o.Observed = makeSnapshot(after, next[2].Payload)
		} else if (status != 409 && status != 412 && !(step == 1 && status == 400)) || stamp != ms {
			return result, denied
		}
		if b.reconcile(p, sig, o, ed25519.Sign(witness, signed("observation", o))) != nil {
			return result, denied
		}
		head, n, e = b.head(Digest{})
		if e != nil || n != 9+2*step || head.Pending != (Plan{}) {
			return result, denied
		}
		result.Verified++
		before = after
	}
	return result, nil
}

// No force flag, ignore-missing option, automatic rename or fallback. The
// journal index fixes the exact probe. The stale probe changes only the hash.
func tryPut(ctx context.Context, c writeprobe.Config, p permit, step int, data []byte, t http.RoundTripper) (int, error) {
	oldBody, newBody := "fixture-a", "fixture-b"
	if step == 3 {
		oldBody, newBody = "fixture-b", "fixture-c"
	}
	if step < 0 || step > 3 || p.Target != c.Root+"/check/original" || p.Source != p.Target || !name.MatchString(p.Target) ||
		!mountID.MatchString(p.Scope.Mount) || p.Scope.Mount == c.ProtectedMount || p.Scope.Account == c.ProtectedAccount ||
		p.Scope.Root != c.Root || p.Old.Modified <= 0 || p.Old.Bytes != 9 || p.Old.MD5 != fmt.Sprintf("%x", md5.Sum([]byte(oldBody))) ||
		string(data) != newBody || p.Body != sha256.Sum256(data) {
		return 0, denied
	}
	q := url.Values{"path": {c.Root + "/check"}, "filename": {"original"}, "info": {"true"}, "autorename": {"false"}}
	if step > 0 {
		q.Set("overwriteIfSize", "9")
		q.Set("overwriteIfModified", strconv.FormatInt(p.Old.Modified, 10))
		q.Set("overwriteIfHash", p.Old.MD5)
		if step == 1 {
			q.Set("overwriteIfHash", fmt.Sprintf("%x", md5.Sum([]byte("stale"))))
		}
	}
	var buf bytes.Buffer
	w := multipart.NewWriter(&buf)
	part, e := w.CreateFormFile("file", "original")
	if e != nil {
		return 0, denied
	}
	if _, e = part.Write(data); e != nil || w.Close() != nil || buf.Len() > 1024 {
		return 0, denied
	}
	route := "/content/api/v2/mounts/" + p.Scope.Mount + "/files/put?" + q.Encode()
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	req, e := http.NewRequestWithContext(ctx, "POST", "https://app.koofr.net"+route, &buf)
	if e != nil || req.URL.RequestURI() != route {
		return 0, denied
	}
	req.GetBody = nil
	req.SetBasicAuth(c.Email, c.Password)
	req.Header.Set("Content-Type", w.FormDataContentType())
	req.Header.Set("User-Agent", "go koofrclient")
	req.Header.Set("Accept-Encoding", "identity")
	if c.Reserve(16384) != nil || ctx.Err() != nil || time.Now().Unix() >= p.Expiry {
		return 0, denied
	}
	res, e := t.RoundTrip(req)
	if e != nil {
		return 0, denied
	}
	defer res.Body.Close()
	if res.ContentLength >= 16384 || res.Uncompressed || len(res.Header.Values("Location")) > 0 || len(res.Header.Values("Content-Encoding")) > 0 || len(res.Trailer) > 0 || len(res.Header.Values("Content-Range")) > 0 {
		return res.StatusCode, denied
	}
	raw, e := io.ReadAll(io.LimitReader(res.Body, 16384))
	if c.Record(int64(len(raw))) != nil || len(raw) >= 16384 || e != nil || len(res.Trailer) != 0 || ctx.Err() != nil || res.ContentLength >= 0 && res.ContentLength != int64(len(raw)) {
		return res.StatusCode, denied
	}
	if res.StatusCode == 200 || res.StatusCode == 201 {
		if validateResult(creation{false, p.Target, string(data)}, raw) != nil {
			return res.StatusCode, denied
		}
	}
	return res.StatusCode, nil
}
