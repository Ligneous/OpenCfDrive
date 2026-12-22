//go:build writelab

package reservation

import (
	"bytes"
	"context"
	"crypto/ed25519"
	"crypto/md5"
	"crypto/rand"
	"crypto/tls"
	"encoding/json"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/url"
	"os"
	"path"
	"path/filepath"
	"time"

	"example.org/koofrcontract/internal/strict"
	"example.org/koofrcontract/internal/writeprobe"
)

// Enrollment and the credential source live outside the desktop. There is
// intentionally no URL, arbitrary body, operation or path on the wire.
type Initial struct {
	Directory      string
	Build, Binding Digest
	Candidate      writeprobe.Config
	Empty          writeprobe.Evidence
}

type Receipt struct {
	Reserved, Verified int
	Payload            int64
}

// Provision is available only in a dedicated lab build. The observer does
// fresh GETs and has no access to the body of a mutation response.
func (a Initial) Provision(ctx context.Context) (Receipt, error) {
	return a.run(ctx, writeprobe.Observe, fixedTransport())
}

func fixedTransport() *http.Transport {
	return &http.Transport{
		TLSClientConfig:   &tls.Config{MinVersion: tls.VersionTLS12},
		DisableKeepAlives: true, DisableCompression: true, MaxConnsPerHost: 1,
		ResponseHeaderTimeout: 12 * time.Second, TLSHandshakeTimeout: 10 * time.Second, MaxResponseHeaderBytes: 16384,
	}
}

type observer func(context.Context, writeprobe.Config, [32]byte, string, int) (writeprobe.Evidence, error)

func (a Initial) run(ctx context.Context, observe observer, t http.RoundTripper) (Receipt, error) {
	var out Receipt
	c, d := a.Candidate, a.Empty
	s := scope{Account: d.Account, Build: a.Build, Run: a.Binding, Mount: d.Mount, Root: c.Root}
	tree := initialTree(s)
	if !filepath.IsAbs(a.Directory) || a.Binding == (Digest{}) || a.Build == (Digest{}) || !name.MatchString(tree[2].Target) ||
		d.Account == c.ProtectedAccount || d.Mount == c.ProtectedMount || !mountID.MatchString(d.Mount) ||
		d.Tree != hash(tree[:0]) || d.Recovery == ([32]byte{}) || d.At > time.Now().Unix() || d.At < time.Now().Unix()-900 || c.Record == nil || c.Reserve == nil {
		return out, denied
	}
	// A second process may not initialize a new budget, even if the first
	// stopped between reservation and dispatch. Never resume by counting files.
	if os.Mkdir(a.Directory, 0700) != nil {
		return out, denied
	}
	issuer, signer, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return out, denied
	}
	defer clear(signer)
	witness, recorder, err := ed25519.GenerateKey(rand.Reader)
	if err != nil {
		return out, denied
	}
	defer clear(recorder)
	first := record{Total: Budget{Headroom: 16 << 20}, Outcome: fmt.Sprintf("empty:%x", hash(s))}
	b := broker{Journal: filepath.Join(a.Directory, "journal"), Witness: filepath.Join(a.Directory, "witness"), Scope: s, Genesis: hash(first), MaxOperations: 3, Issuer: issuer, Observer: witness}
	for _, dir := range []string{b.Journal, b.Witness} {
		if os.Mkdir(dir, 0700) != nil || appendRecord(dir, 0, first) != nil {
			return out, denied
		}
	}
	x := smallExperiment{Gate: b, ProtectedAccount: c.ProtectedAccount, ProtectedMount: c.ProtectedMount}
	for i, op := range tree {
		head, _, e := b.head(Digest{})
		if e != nil {
			return out, denied
		}
		var nonce Digest
		if _, e = rand.Read(nonce[:]); e != nil {
			return out, denied
		}
		g := bootstrapGrant{Scope: s, Previous: hash(head), Nonce: nonce, Body: op.digest(), Step: i, Limit: b.MaxOperations, Expiry: time.Now().Unix() + 60}
		signature := ed25519.Sign(signer, signed("provision", g))
		for _, final := range []bool{false, true} {
			count := i
			if final {
				count++
			}
			evidence, err := observe(ctx, c, s.Account, s.Mount, count)
			if err != nil {
				return out, err
			}
			if evidence.Account != s.Account || evidence.Mount != s.Mount || evidence.Recovery != d.Recovery || ctx.Err() != nil {
				return out, denied
			}
			tip, _, err := b.head(Digest{})
			if err != nil {
				return out, denied
			}
			// Only a successful strict observation certifies all of these predicates.
			view := bootstrapView{Grant: hash(g), Head: hash(tip), Owner: evidence.Account, Tree: evidence.Tree, Recovery: evidence.Recovery, Scope: s,
				Native: true, Primary: true, Online: true, Private: true, Writable: true, NoShares: true, SoleMount: true, Complete: true, At: evidence.At, Final: final}
			proof := ed25519.Sign(recorder, signed("inventory", view))
			if final {
				if x.observeCreation(g, signature, view, proof) != nil {
					return out, denied
				}
				out.Verified++
			} else {
				if x.provision(g, signature, view, proof, func(actual creation) error {
					out.Reserved++
					out.Payload += int64(len(actual.Payload))
					if actual != op || ctx.Err() != nil {
						return denied
					}
					return post(ctx, t, c, s, i, actual)
				}) != nil {
					return out, denied
				}
			}
		}
	}
	last, n, e := b.head(Digest{})
	if e != nil || n != 7 || last.Pending != (Plan{}) || last.Total != (Budget{Headroom: 16 << 20, Objects: 3, Bytes: 9, Uploaded: 9}) {
		return out, denied
	}
	return out, nil
}

func post(parent context.Context, t http.RoundTripper, c writeprobe.Config, s scope, i int, op creation) error {
	if i < 0 || i >= 3 || !mountID.MatchString(s.Mount) || s.Mount == c.ProtectedMount || s.Account == c.ProtectedAccount || s.Root != c.Root ||
		!name.MatchString(s.Root+"/check/original") || op != initialTree(s)[i] {
		return denied
	}
	return sendCreation(parent, t, c, s, i, op)
}

func sendCreation(parent context.Context, t http.RoundTripper, c writeprobe.Config, s scope, i int, op creation) error {
	if !mountID.MatchString(s.Mount) || s.Mount == c.ProtectedMount || s.Account == c.ProtectedAccount || s.Root != c.Root ||
		!name.MatchString(s.Root+"/check/original") || i < 0 || i > 3 || i == 3 && op != markerItem(s) || i < 3 && op != initialTree(s)[i] {
		return denied
	}
	ctx, cancel := context.WithTimeout(parent, 20*time.Second)
	defer cancel()
	route := "/api/v2/mounts/" + s.Mount + "/files/"
	q := url.Values{"path": {path.Dir(op.Target)}}
	var body bytes.Buffer
	kind := "application/json"
	if op.Folder {
		route += "folder"
		data, _ := json.Marshal(struct {
			Name string `json:"name"`
		}{path.Base(op.Target)})
		body.Write(data)
	} else {
		route = "/content" + route + "put"
		q.Set("filename", path.Base(op.Target))
		q.Set("info", "true")
		q.Set("autorename", "false")
		writer := multipart.NewWriter(&body)
		part, e := writer.CreateFormFile("file", path.Base(op.Target))
		if e != nil {
			return denied
		}
		if _, e = io.WriteString(part, op.Payload); e != nil || writer.Close() != nil {
			return denied
		}
		kind = writer.FormDataContentType()
	}
	target := route + "?" + q.Encode()
	req, e := http.NewRequestWithContext(ctx, "POST", "https://app.koofr.net"+target, &body)
	if e != nil || req.URL.RequestURI() != target || req.ContentLength > 1024 || ctx.Err() != nil {
		return denied
	}
	req.GetBody = nil
	req.Header.Set("Content-Type", kind)
	req.Header.Set("User-Agent", "go koofrclient")
	req.Header.Set("Accept-Encoding", "identity")
	req.SetBasicAuth(c.Email, c.Password)
	const limit = 16384
	if c.Reserve(limit) != nil {
		return denied
	}
	res, e := t.RoundTrip(req)
	if e != nil {
		return denied
	}
	defer res.Body.Close()
	fmt.Printf("step=%d response_status=%d\n", i+1, res.StatusCode)
	if (res.StatusCode != 200 && res.StatusCode != 201) || res.Uncompressed || len(res.Trailer) != 0 || res.ContentLength >= limit {
		return denied
	}
	for _, k := range []string{"Location", "Content-Range", "Content-Encoding", "Trailer"} {
		if len(res.Header.Values(k)) > 0 {
			return denied
		}
	}
	raw, e := io.ReadAll(io.LimitReader(res.Body, limit))
	if c.Record(int64(len(raw))) != nil || e != nil || len(raw) >= limit || len(res.Trailer) != 0 || ctx.Err() != nil ||
		(res.ContentLength >= 0 && res.ContentLength != int64(len(raw))) {
		return denied
	}
	return validateResult(op, raw)
}

func validateResult(op creation, raw []byte) error {
	if len(raw) == 0 && op.Folder {
		return nil
	}
	var fields map[string]json.RawMessage
	if !strict.UniqueJSON(raw) || json.Unmarshal(raw, &fields) != nil || fields == nil {
		return denied
	}
	eq := func(k string, v string) bool {
		var got string
		return json.Unmarshal(fields[k], &got) == nil && got == v
	}
	if fields["error"] != nil || fields["path"] != nil && !eq("path", op.Target) {
		return denied
	}
	if op.Folder {
		if fields["name"] != nil && !eq("name", path.Base(op.Target)) || fields["type"] != nil && !eq("type", "dir") {
			return denied
		}
	} else if !eq("name", path.Base(op.Target)) || string(fields["size"]) != "9" || !eq("hash", fmt.Sprintf("%x", md5.Sum([]byte(op.Payload)))) || fields["type"] != nil && !eq("type", "file") {
		return denied
	}
	return nil
}
