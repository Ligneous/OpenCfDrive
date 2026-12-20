package reservation

import (
	"crypto/ed25519"
	"crypto/md5"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	sdk "github.com/koofr/go-koofrclient"
)

func emptyExperiment(t *testing.T) (smallExperiment, authorities) {
	r, a, _ := setup(t)
	b := r.Gate
	b.Journal, b.Witness = t.TempDir(), t.TempDir()
	first := record{Total: Budget{Headroom: 100}}
	b.Genesis = hash(first)
	b.MaxOperations = 100
	if appendRecord(b.Journal, 0, first) != nil || appendRecord(b.Witness, 0, first) != nil {
		t.Fatal("genesis")
	}
	return smallExperiment{b, hash("private"), "private"}, a
}

func grantFor(t *testing.T, x smallExperiment, step int) (bootstrapGrant, bootstrapView) {
	tip, _, e := x.Gate.head(Digest{})
	if e != nil {
		t.Fatal("initial head")
	}
	s := x.Gate.Scope
	tree := initialTree(s)
	now := time.Now().Unix()
	g := bootstrapGrant{Scope: s, Previous: hash(tip), Nonce: hash(step), Body: tree[step].digest(), Step: step, Limit: 100, Expiry: now + 60}
	return g, bootstrapView{Grant: hash(g), Head: hash(tip), Owner: s.Account, Tree: hash(tree[:step]), Recovery: hash("intact history"), Scope: s,
		Native: true, Primary: true, Online: true, Private: true, Writable: true, NoShares: true, SoleMount: true, Complete: true, At: now}
}

func TestInitialProvisioning(t *testing.T) {
	x, a := emptyExperiment(t)
	var calls atomic.Int32
	// Derive the observed tree from actual TLS requests, never from the permit.
	actual := make(chan creation, 3)
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		step := calls.Add(1) - 1
		refuse := func() { t.Error("unexpected request"); w.WriteHeader(400) }
		if step >= 3 || r.Method != "POST" || r.Header.Get("Authorization") != "" {
			refuse()
			return
		}
		dir := r.URL.Query().Get("path")
		expected := initialTree(x.Gate.Scope)[step]
		if dir != path.Dir(expected.Target) {
			refuse()
			return
		}
		query := url.Values{"path": {dir}}
		route := "/api/v2/mounts/test/files/"
		if r.RequestURI == route+"folder?"+query.Encode() {
			data, e := io.ReadAll(io.LimitReader(r.Body, 256))
			var folder sdk.FolderCreate
			if e != nil || !expected.Folder || json.Unmarshal(data, &folder) != nil ||
				folder.Name != path.Base(expected.Target) || strings.TrimSpace(string(data)) != fmt.Sprintf(`{"name":%q}`, folder.Name) {
				refuse()
				return
			}
			actual <- creation{true, path.Join(dir, folder.Name), ""}
			w.WriteHeader(201)
			return
		}
		query.Set("filename", "original")
		query.Set("info", "true")
		query.Set("autorename", "false")
		if expected.Folder || r.RequestURI != "/content"+route+"put?"+query.Encode() {
			refuse()
			return
		}
		reader, e := r.MultipartReader()
		if e != nil {
			refuse()
			return
		}
		part, e := reader.NextPart()
		if e != nil || part.FormName() != "file" {
			refuse()
			return
		}
		data, e := io.ReadAll(io.LimitReader(part, 10))
		if e != nil || string(data) != "fixture-a" {
			refuse()
			return
		}
		if _, e = reader.NextPart(); e != io.EOF {
			refuse()
			return
		}
		actual <- creation{false, path.Join(dir, "original"), string(data)}
		fmt.Fprintf(w, `{"name":"original","size":9,"hash":"%x"}`, md5.Sum(data))
	}))
	defer server.Close()
	api := sdk.NewKoofrClient(server.URL, false)
	api.Client = server.Client()
	api.Client.Timeout = 5 * time.Second
	api.Client.CheckRedirect = func(*http.Request, []*http.Request) error { return denied }
	observed := []creation{}
	for i := 0; i < 3; i++ {
		g, v := grantFor(t, x, i)
		sign := ed25519.Sign(a.issuer, signed("provision", g))
		prove := func() []byte { return ed25519.Sign(a.observer, signed("inventory", v)) }
		send := func(op creation) error {
			pending, n, err := x.Gate.head(Digest{})
			if err != nil || n != 2*i+2 || pending.Pending.Binding != hash(g) || pending.Total.Uploaded != int64(len(op.Payload)) {
				t.Fatal("reservation")
			}
			parent, name := path.Split(op.Target)
			parent = path.Clean(parent)
			if op.Folder {
				return api.FilesNewFolder("test", parent, name)
			}
			info, err := api.FilesPutWithOptions("test", parent, name, strings.NewReader(op.Payload), &sdk.PutOptions{NoRename: true})
			if err != nil || info == nil || info.Name != name || info.Size != 9 || info.Hash != fmt.Sprintf("%x", md5.Sum([]byte(op.Payload))) {
				return denied
			}
			return nil
		}
		if x.provision(g, sign, v, prove(), send) != nil || x.provision(g, sign, v, prove(), send) == nil {
			t.Fatal("send or replay", i)
		}
		select {
		case op := <-actual:
			observed = append(observed, op)
		default:
			t.Fatal("no observation")
		}
		pending, _, _ := x.Gate.head(Digest{})
		v.Head = hash(pending)
		v.Final = true
		v.Tree = hash("renamed or extra")
		if x.observeCreation(g, sign, v, prove()) == nil {
			t.Fatal("extra object")
		}
		v.Tree = hash(observed)
		if x.observeCreation(g, sign, v, prove()) != nil || x.observeCreation(g, sign, v, prove()) == nil {
			t.Fatal("finality", i)
		}
	}
	state, n, e := x.Gate.head(Digest{})
	if e != nil || n != 7 || calls.Load() != 3 || state.Total != (Budget{Objects: 3, Bytes: 9, Uploaded: 9, Headroom: 100}) {
		t.Fatal("totals")
	}
}

func TestProvisioningNeedsDedicatedAccountAndSeparateFinality(t *testing.T) {
	x, a := emptyExperiment(t)
	g, v := grantFor(t, x, 0)
	sign := ed25519.Sign(a.issuer, signed("provision", g))
	calls := 0
	run := func(gate smallExperiment, w bootstrapView) error {
		return gate.provision(g, sign, w, ed25519.Sign(a.observer, signed("inventory", w)), func(creation) error { calls++; return io.ErrUnexpectedEOF })
	}
	for _, edit := range []func(*smallExperiment, *bootstrapView){
		func(x *smallExperiment, v *bootstrapView) { x.ProtectedAccount = v.Owner },
		func(x *smallExperiment, v *bootstrapView) { x.ProtectedMount = v.Scope.Mount },
		func(_ *smallExperiment, v *bootstrapView) { v.Complete = false },
		func(_ *smallExperiment, v *bootstrapView) { v.Owner = hash("another") },
		func(_ *smallExperiment, v *bootstrapView) { v.SoleMount = false },
		func(_ *smallExperiment, v *bootstrapView) { v.NoShares = false },
		func(_ *smallExperiment, v *bootstrapView) { v.Tree = hash("occupied") },
		func(_ *smallExperiment, v *bootstrapView) { v.Scope.Mount = "other" },
		func(_ *smallExperiment, v *bootstrapView) { v.Recovery = Digest{} },
	} {
		gate, w := x, v
		edit(&gate, &w)
		if run(gate, w) == nil || calls != 0 {
			t.Fatal("scope bypass")
		}
	}
	if run(x, v) == nil || run(x, v) == nil || calls != 1 {
		t.Fatal("unknown result replayed")
	}
	state, n, e := x.Gate.head(Digest{})
	if e != nil || n != 2 || state.Pending.Binding != hash(g) {
		t.Fatal("lost hold")
	}
}
