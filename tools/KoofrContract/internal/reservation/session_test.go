//go:build writelab

package reservation

import (
	"context"
	"crypto/sha256"
	"example.org/koofrcontract/internal/writeprobe"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

type checkedTransport func(*http.Request) (*http.Response, error)

func (t checkedTransport) RoundTrip(r *http.Request) (*http.Response, error) { return t(r) }
func TestSessionOnlyBoundChanges(t *testing.T) {
	c := writeprobe.Config{Root: "/ocfd-lab-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", ProtectedMount: "other", ProtectedAccount: hash("other"), Reserve: func(int64) error { return nil }, Record: func(int64) error { return nil }}
	s := scope{Mount: "lab", Account: hash("sample"), Root: c.Root}
	op := creation{false, c.Root + "/native22/note.txt", "second-sync"}
	p := permit{Scope: s, Target: op.Target, Body: sha256.Sum256([]byte(op.Payload)), Bytes: 11, Old: version{writeprobe.Library(5)[3].MD5(), 10, 1700000000000}, Expiry: time.Now().Unix() + 60}
	calls := 0
	tr := checkedTransport(func(r *http.Request) (*http.Response, error) {
		calls++
		q := r.URL.Query()
		if r.URL.Host != "app.koofr.net" || r.Method != "POST" || q.Get("autorename") != "false" || q.Get("overwriteIfHash") != p.Old.MD5 || q.Get("overwriteIfModified") != "1700000000000" || q.Get("overwriteIfSize") != "10" || q.Get("path") != c.Root+"/native22" || q.Get("filename") != "note.txt" {
			t.Fatal("unsafe")
		}
		w := httptest.NewRecorder()
		w.WriteHeader(409)
		return w.Result(), nil
	})
	for i, bad := range []permit{{}, p, p, p} {
		switch i {
		case 1:
			bad.Target += "/.."
		case 2:
			bad.Body = Digest{}
		case 3:
			bad.Old.MD5 = ""
		}
		if sendSession(context.Background(), c, bad, op, 6, tr) == nil {
			t.Fatal("invalid")
		}
	}
	if calls != 0 {
		t.Fatal("forwarded")
	}
	bad := p
	bad.Scope.Mount = c.ProtectedMount
	if sendSession(context.Background(), c, bad, op, 6, tr) == nil || calls != 0 {
		t.Fatal("other mount")
	}
	if sendSession(context.Background(), c, p, op, 6, tr) == nil || calls != 1 {
		t.Fatal("fallback")
	}
	if _, err := chargeSession(Budget{Uploaded: 128 << 20}, 5); err == nil {
		t.Fatal("budget")
	}
	if _, err := chargeSession(Budget{Displaced: 16 << 20, Headroom: 9}, 6); err == nil {
		t.Fatal("history budget")
	}
}
