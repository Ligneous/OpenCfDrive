//go:build writelab

package reservation

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/md5"
	"crypto/rand"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"example.org/koofrcontract/internal/strict"
	"example.org/koofrcontract/internal/writeprobe"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/url"
	"os"
	"path"
	"path/filepath"
	"strconv"
	"strings"
	"time"
)

// A separate, one-way extension. The previous namespaces are read-only.
type Extension struct {
	Initial
	Image, Policy, Traffic Digest
	Current, Review        Digest
}

func (x Extension) previous() (record, int64, error) {
	a := x.Initial
	d := a.Empty
	s := scope{Account: d.Account, Build: a.Build, Run: a.Binding, Mount: d.Mount, Root: a.Candidate.Root}
	genesis := record{Total: Budget{Headroom: 16 << 20}, Outcome: fmt.Sprintf("empty:%x", hash(s))}
	b := broker{Journal: filepath.Join(a.Directory, "journal"), Witness: filepath.Join(a.Directory, "witness"), Genesis: hash(genesis)}
	tip, n, err := b.head(Digest{})
	if err != nil || n != 21 || tip.Pending != (Plan{}) || !strings.HasPrefix(tip.Outcome, "observed-marker-absence-and-trash:") || tip.Total != (Budget{Objects: 4, Bytes: 18, Uploaded: 54, Displaced: 54, Headroom: (16 << 20) - 54}) {
		return record{}, 0, denied
	}
	raw, err := os.ReadFile(filepath.Join(b.Journal, "00019.json"))
	var r record
	if err != nil || json.Unmarshal(raw, &r) != nil || hash(r) != tip.Previous || r.Pending.Operation != "marker-delete" {
		return record{}, 0, denied
	}
	return tip, r.Pending.Expiry - 60, nil
}

func (x Extension) chain(initialize bool) (broker, int64, error) {
	prior, since, err := x.previous()
	if err != nil || x.Image == (Digest{}) || x.Policy == (Digest{}) || x.Traffic == (Digest{}) {
		return broker{}, 0, denied
	}
	s := scope{Account: x.Empty.Account, Build: x.Image, Run: x.Binding, Mount: x.Empty.Mount, Root: x.Candidate.Root}
	dir := filepath.Join(filepath.Dir(x.Directory), "continuous22")
	first := record{Total: prior.Total, Outcome: fmt.Sprintf("extension-v1:%x", hash([]Digest{hash(prior), hash(s), x.Policy, x.Traffic}))}
	b := broker{Journal: filepath.Join(dir, "journal"), Witness: filepath.Join(dir, "witness"), Genesis: hash(first), Scope: s}
	if initialize {
		for _, p := range []string{dir, b.Journal, b.Witness} {
			if os.Mkdir(p, 0700) != nil {
				return broker{}, 0, denied
			}
		}
		if b.advance(0, first) != nil {
			return broker{}, 0, denied
		}
	}
	return b, since, nil
}

func (x Extension) Initialize() error { _, _, err := x.chain(true); return err }

func (x Extension) LibraryAnchor() (Digest, Budget, int64, error) {
	d, err := x.TerminalReceipt()
	if err != nil {
		return Digest{}, Budget{}, 0, denied
	}
	b, since, err := x.chain(false)
	if err != nil {
		return Digest{}, Budget{}, 0, denied
	}
	tip, n, err := b.head(Digest{})
	if err != nil || n != 19 || hash(tip) != d {
		return Digest{}, Budget{}, 0, denied
	}
	return d, tip.Total, since, nil
}

// TerminalReceipt rejects every state in which a write could still be
// outstanding or the next transition could mutate the library.
func (x Extension) TerminalReceipt() (Digest, error) {
	b, _, err := x.chain(false)
	if err != nil {
		return Digest{}, denied
	}
	tip, count, err := b.head(Digest{})
	if err != nil || count != 19 || tip.Pending != (Plan{}) || tip.Settled == (Digest{}) ||
		!strings.HasPrefix(tip.Outcome, "observed:") {
		return Digest{}, denied
	}
	return hash(tip), nil
}

func (x Extension) PendingHead() (Digest, error) {
	b, _, e := x.chain(false)
	if e != nil {
		return Digest{}, denied
	}
	r, n, e := b.head(Digest{})
	if e != nil || n != 4 || r.Pending.Operation != "session-2" || r.Pending.Target != x.Candidate.Root+"/native22/original" || r.Pending.Body != sha256.Sum256([]byte(writeprobe.Library(2)[0].Text)) {
		return Digest{}, denied
	}
	return hash(r), nil
}

// Read-only recovery. A missing object is not permission to retry.
func (x Extension) Reconcile(ctx context.Context) (Report, error) {
	var none Report
	tip, e := x.PendingHead()
	if e != nil || tip != x.Review {
		return none, denied
	}
	b, since, e := x.chain(false)
	if e != nil {
		return none, denied
	}
	r, n, e := b.head(Digest{})
	if e != nil || hash(r) != tip {
		return none, denied
	}
	v, e := writeprobe.InspectSession(ctx, x.Candidate, x.Empty, since, 2, 0)
	if e != nil {
		return none, e
	}
	if string(v.Payload) != writeprobe.Library(2)[0].Text {
		return none, denied
	}
	before := v
	before.Step = 1
	before.Times[0] = 0
	if viewDigest(before) != r.Pending.Version {
		return none, denied
	}
	pub, key, e := ed25519.GenerateKey(rand.Reader)
	if e != nil {
		return none, denied
	}
	defer clear(key)
	msg := signed("recovered-creation", []Digest{tip, x.Current, viewDigest(v)})
	if !ed25519.Verify(pub, msg, ed25519.Sign(key, msg)) || ctx.Err() != nil || b.advance(n, record{Previous: tip, Settled: hash(r.Pending), Total: r.Total, Outcome: fmt.Sprintf("observed:%x", viewDigest(v))}) != nil {
		return none, denied
	}
	return Report{Step: 2, Times: v.Times}, nil
}

type Report struct {
	Step  int
	Times [5]int64
	Data  []byte
}

func itemIndex(step int) int {
	return [...]int{-1, -1, 0, 1, 2, 3, 3, 4, 0, 3}[step]
}
func viewDigest(v writeprobe.Inventory) Digest {
	v.Payload = nil
	v.At = 0
	return hash(v)
}

func chargeSession(old Budget, step int) (Budget, error) {
	if step < 1 || step > 9 || step+10 > 100 {
		return old, denied
	}
	i := itemIndex(step)
	if i < 0 {
		old.Objects++
	} else {
		now := int64(len(writeprobe.Library(step)[i].Text))
		if now > 4<<20 {
			return old, denied
		}
		previous := writeprobe.Library(step - 1)
		if i >= len(previous) {
			old.Objects++
		} else {
			size := int64(len(previous[i].Text))
			old.Headroom -= size
			old.Displaced += size
			old.Bytes -= size
		}
		old.Bytes += now
		old.Uploaded += now
	}
	if old.Objects > 20 || old.Bytes > 16<<20 || old.Uploaded > 128<<20 || old.Displaced > 16<<20 || old.Headroom < 0 {
		return old, denied
	}
	return old, nil
}

// Reads never enable a write. There is one possible next transition for
// each state, including the two cloud-side changes and a deliberate conflict.
func (x Extension) Run(ctx context.Context, step, read int) (Report, error) {
	var none Report
	b, since, e := x.chain(false)
	if e != nil {
		return none, e
	}
	tip, n, e := b.head(Digest{})
	if e != nil || n%2 == 0 || n > 19 {
		return none, errors.New("ledger-hold")
	}
	state := n / 2
	if step < 0 || step > 9 || step != 0 && (step != state+1 || read != -1) || read < -1 || read >= len(writeprobe.Library(state)) {
		return none, denied
	}
	c := x.Candidate
	b.Scope.Build = x.Current
	before, e := writeprobe.InspectSession(ctx, c, x.Empty, since, state, read)
	if e != nil {
		return none, e
	}
	if state > 0 && tip.Outcome != fmt.Sprintf("observed:%x", viewDigest(before)) {
		return none, errors.New("state-drift")
	}
	if step == 0 {
		return Report{state, before.Times, before.Payload}, nil
	}
	total, e := chargeSession(tip.Total, step)
	if e != nil {
		return none, e
	}
	i := itemIndex(step)
	dir := c.Root + "/native22"
	op := creation{Folder: true, Target: dir}
	old := version{}
	if i >= 0 {
		file := writeprobe.Library(step)[i]
		op = creation{false, dir + "/" + file.Name, file.Text}
		if prev := writeprobe.Library(state); i < len(prev) {
			old = version{prev[i].MD5(), int64(len(prev[i].Text)), before.Times[i]}
		}
	}
	grant := permit{Scope: b.Scope, Previous: hash(tip), Before: snapshot{Members: viewDigest(before), Trash: before.Trash, Versions: hash(before.Times)}, Operation: fmt.Sprintf("session-%d", step), Target: op.Target, Body: sha256.Sum256([]byte(op.Payload)), Old: old, Bytes: int64(len(op.Payload)), Expiry: before.At + 90, OperationCap: 100}
	if _, e = rand.Read(grant.Nonce[:]); e != nil {
		return none, denied
	}
	public, key, e := ed25519.GenerateKey(rand.Reader)
	if e != nil {
		return none, denied
	}
	defer clear(key)
	msg := signed("session22", grant)
	sig := ed25519.Sign(key, msg)
	pending := Plan{Nonce: grant.Nonce, Binding: hash(grant), Version: viewDigest(before), Body: grant.Body, Operation: grant.Operation, Target: op.Target, Before: old.Bytes, After: grant.Bytes, Expiry: grant.Expiry}
	if !ed25519.Verify(public, msg, sig) || time.Now().Unix() >= grant.Expiry || b.advance(n, record{Previous: hash(tip), Pending: pending, Total: total}) != nil {
		return none, denied
	}
	if e = sendSession(ctx, c, grant, op, step, fixedTransport()); e != nil {
		return none, e
	}
	after, e := writeprobe.InspectSession(ctx, c, x.Empty, since, step, i)
	if e != nil {
		return none, e
	}
	if after.Retained != before.Retained || after.Trash != before.Trash || !bytes.Equal(after.Payload, []byte(op.Payload)) {
		return none, denied
	}
	for k, t := range before.Times {
		if k != i && after.Times[k] != t {
			return none, denied
		}
	}
	held, m, e := b.head(Digest{})
	if e != nil || m != n+1 || held.Pending != pending || held.Total != total {
		return none, denied
	}
	observer, sk, e := ed25519.GenerateKey(rand.Reader)
	if e != nil {
		return none, denied
	}
	defer clear(sk)
	observation := signed("session22-receipt", []Digest{hash(grant), hash(held), viewDigest(after)})
	if !ed25519.Verify(observer, observation, ed25519.Sign(sk, observation)) || ctx.Err() != nil || b.advance(m, record{Previous: hash(held), Settled: hash(pending), Total: total, Outcome: fmt.Sprintf("observed:%x", viewDigest(after))}) != nil {
		return none, denied
	}
	return Report{step, after.Times, nil}, nil
}

func sendSession(ctx context.Context, c writeprobe.Config, p permit, op creation, step int, t http.RoundTripper) error {
	if step < 1 || step > 9 || p.Scope.Root != c.Root || !name.MatchString(c.Root+"/check/original") || p.Scope.Account == c.ProtectedAccount || !mountID.MatchString(p.Scope.Mount) || p.Scope.Mount == c.ProtectedMount || p.Body != sha256.Sum256([]byte(op.Payload)) || p.Target != op.Target || p.Bytes != int64(len(op.Payload)) {
		return denied
	}
	base := "/api/v2/mounts/" + p.Scope.Mount + "/files/"
	dir := c.Root + "/native22"
	var buf bytes.Buffer
	route := base + "folder?" + url.Values{"path": {c.Root}}.Encode()
	media := "application/json"
	if step == 1 {
		if op != (creation{Folder: true, Target: dir}) {
			return denied
		}
		buf.WriteString(`{"name":"native22"}`)
	} else {
		i := itemIndex(step)
		file := writeprobe.Library(step)[i]
		if op.Folder || op.Target != dir+"/"+file.Name || op.Payload != file.Text {
			return denied
		}
		q := url.Values{"path": {dir}, "filename": {file.Name}, "info": {"true"}, "autorename": {"false"}}
		if prev := writeprobe.Library(step - 1); i < len(prev) {
			if p.Old.MD5 != prev[i].MD5() || p.Old.Modified <= 0 || p.Old.Bytes != int64(len(prev[i].Text)) {
				return denied
			}
			q.Set("overwriteIfHash", p.Old.MD5)
			q.Set("overwriteIfSize", strconv.FormatInt(p.Old.Bytes, 10))
			q.Set("overwriteIfModified", strconv.FormatInt(p.Old.Modified, 10))
		} else if p.Old != (version{}) {
			return denied
		}
		route = "/content" + base + "put?" + q.Encode()
		w := multipart.NewWriter(&buf)
		part, e := w.CreateFormFile("file", path.Base(p.Target))
		if e != nil {
			return denied
		}
		if _, e = io.WriteString(part, op.Payload); e != nil || w.Close() != nil {
			return denied
		}
		media = w.FormDataContentType()
	}
	req, e := http.NewRequestWithContext(ctx, "POST", "https://app.koofr.net"+route, &buf)
	if e != nil || req.URL.RequestURI() != route || ctx.Err() != nil {
		return denied
	}
	req.GetBody = nil
	req.Header.Set("Content-Type", media)
	req.Header.Set("User-Agent", "go koofrclient")
	req.Header.Set("Accept-Encoding", "identity")
	req.SetBasicAuth(c.Email, c.Password)
	if c.Reserve(16384) != nil || time.Now().Unix() >= p.Expiry {
		return denied
	}
	res, e := t.RoundTrip(req)
	if e != nil {
		return errors.New("post-transport")
	}
	defer res.Body.Close()
	raw, e := io.ReadAll(io.LimitReader(res.Body, 16384))
	if c.Record(int64(len(raw))) != nil || e != nil || len(raw) >= 16384 || res.Uncompressed || len(res.Trailer) != 0 || res.ContentLength >= 0 && res.ContentLength != int64(len(raw)) || res.StatusCode != 200 && res.StatusCode != 201 {
		return errors.New("unconfirmed-post")
	}
	for _, k := range []string{"Content-Encoding", "Content-Range", "Location", "Trailer"} {
		if len(res.Header.Values(k)) != 0 {
			return denied
		}
	}
	if op.Folder {
		return validateResult(op, raw)
	}
	var fields map[string]json.RawMessage
	if !strict.UniqueJSON(raw) || json.Unmarshal(raw, &fields) != nil || fields["error"] != nil {
		return denied
	}
	eq := func(k string, v any) bool { b, _ := json.Marshal(v); return bytes.Equal(fields[k], b) }
	var filename string
	if json.Unmarshal(fields["name"], &filename) != nil || filename != path.Base(op.Target) || fields["type"] != nil && !eq("type", "file") || fields["path"] != nil && !eq("path", op.Target) || !eq("size", p.Bytes) || !eq("hash", fmt.Sprintf("%x", md5.Sum([]byte(op.Payload)))) {
		return errors.New("verify-post")
	}
	return nil
}
