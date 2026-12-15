package main

import (
	"context"
	"example.org/koofrcontract/internal/catalog"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestBoundary(t *testing.T) {
	var reached atomic.Int32
	upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { reached.Add(1) }))
	defer upstream.Close()
	cat := catalog.Sample()
	var refused int
	reject := func(method, path string, change func(*gate, *http.Request)) {
		g := newGate("localhost", "sample", cat)
		g.steps = g.steps[2:]
		r := httptest.NewRequest(method, path, nil)
		r.Host = g.host
		r.Header = http.Header{"Accept": {"application/json"}, "Authorization": {g.auth}, "Accept-Encoding": {"gzip"}, "User-Agent": {"rclone/v1.76.1"}}
		if change != nil {
			change(g, r)
		}
		w := httptest.NewRecorder()
		g.ServeHTTP(w, r)
		if w.Code != 403 || w.Body.Len() != 0 || g.rejected.Load() != 1 || g.bytes != 0 || !g.failed.Load() || reached.Load() != 0 {
			t.Fatal("unsafe disposition")
		}
		refused++
	}
	for _, p := range []string{"/", "%2F", "%2F..", "%2Fcatalog2", "%2FCatalog", "%2Fcatalog%2F..", "%2Fcatalog%2f..%2fprivate", "%252Fcatalog", "%2fcatalog", "%2F%63atalog", "%2Fcat%EF%BC%8Falog", "%2Fcatalog%5C..", "%2Fcatalog&path=%2Fcatalog", "%2Fcatalog&path=%2F", "%2Fcatalog&extra=1", "%2Fcatalog%00"} {
		reject("GET", strings.TrimSuffix(listing, "%2Fcatalog")+p, nil)
	}
	for _, p := range []string{upstream.URL + listing, mounts + "/onedrive/files/list?path=%2Fcatalog", "/content" + mounts + "/fixture/files/get?path=%2Fcatalog%2Foriginal", mounts + "/fixture/files/put", mounts + "/fixture/files/remove", mounts + "/fixture/files/copy", mounts + "/fixture/files/move", mounts, info, info + "%2Fempty"} {
		reject("GET", p, nil)
	}
	for _, method := range []string{"PUT", "PATCH", "POST", "DELETE", "MOVE", "COPY", "HEAD", "OPTIONS"} {
		reject(method, listing, nil)
	}
	for _, edit := range []func(*gate, *http.Request){
		func(g *gate, r *http.Request) { r.Host = upstream.Listener.Addr().String() },
		func(g *gate, r *http.Request) { r.Header.Add("Range", "bytes=0-1") },
		func(g *gate, r *http.Request) { r.Header.Add("Authorization", g.auth) },
		func(g *gate, r *http.Request) { r.Header.Set("Authorization", "other") },
		func(g *gate, r *http.Request) { r.Header.Set("X-HTTP-Method-Override", "DELETE") },
		func(g *gate, r *http.Request) { r.Header.Set("Destination", upstream.URL) },
		func(g *gate, r *http.Request) { r.Body = io.NopCloser(strings.NewReader("x")); r.ContentLength = 1 },
		func(g *gate, r *http.Request) { r.TransferEncoding = []string{"chunked"} },
		func(g *gate, r *http.Request) { r.URL.Path = "/other" },
		func(g *gate, r *http.Request) { g.limit = len(g.replies[listing]) - 1 },
		func(g *gate, r *http.Request) { g.accepted = len(g.steps) },
		func(g *gate, r *http.Request) { g.failed.Store(true) },
		func(g *gate, r *http.Request) { g.lock.Lock() },
	} {
		reject("GET", listing, edit)
	}
	t.Logf("accepted=0 rejected=%d upstream=%d upstream_bytes=0 response_bytes=0", refused, reached.Load())
}

// Simulate loss of the listing receipt after the gateway spent its slot.
// A retry cannot reissue the listing, even with a valid synthetic password.
func TestNativeLostReceipt(t *testing.T) {
	c := native(t)
	g := newGate("", c.pass, catalog.Sample())
	srv := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.RequestURI == listing && !g.failed.Load() {
			rec := httptest.NewRecorder()
			g.ServeHTTP(rec, r)
			g.failed.Store(true)
			conn, _, _ := w.(http.Hijacker).Hijack()
			conn.Close()
			return
		}
		g.ServeHTTP(w, r)
	}))
	g.host = srv.Listener.Addr().String()
	srv.Start()
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	_, err := c.query(ctx, srv.URL, "")
	srv.Close()
	if err == nil || g.accepted != 3 || g.rejected.Load() != 1 {
		t.Fatalf("accepted=%d rejected=%d", g.accepted, g.rejected.Load())
	}
}

func TestWireRefusalAndReplay(t *testing.T) {
	var called atomic.Int32
	upstream := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { called.Add(1) }))
	defer upstream.Close()
	g := newGate("", "sample", catalog.Sample())
	server := httptest.NewUnstartedServer(g)
	g.host = server.Listener.Addr().String()
	server.Start()
	defer server.Close()
	do := func(inject bool) {
		req, _ := http.NewRequest("GET", server.URL+mounts, nil)
		req.Header = http.Header{"Accept": {"application/json"}, "Authorization": {g.auth}, "Accept-Encoding": {"gzip"}, "User-Agent": {"rclone/v1.76.1"}}
		if inject {
			req.Header.Set("Destination", upstream.URL)
		}
		res, err := server.Client().Do(req)
		if err != nil {
			t.Fatal("request")
		}
		defer res.Body.Close()
		if res.StatusCode != 403 || res.ContentLength != 0 {
			t.Fatal("unexpected wire response")
		}
	}
	do(true)
	do(false)
	server.Close()
	if called.Load() != 0 || g.accepted != 0 || g.rejected.Load() != 2 {
		t.Fatal("replay after denial")
	}
}

func TestCumulativeBudget(t *testing.T) {
	g := newGate("localhost", "sample", catalog.Sample())
	g.limit = len(g.replies[mounts]) + len(g.replies[info]) - 1
	for i, path := range []string{mounts, info} {
		r := httptest.NewRequest("GET", path, nil)
		r.Host = g.host
		r.Header = http.Header{"Accept": {"application/json"}, "Authorization": {g.auth}, "Accept-Encoding": {"gzip"}, "User-Agent": {"rclone/v1.76.1"}}
		w := httptest.NewRecorder()
		g.ServeHTTP(w, r)
		if w.Code != []int{200, 403}[i] {
			t.Fatal("wrong budget decision")
		}
	}
	if !g.failed.Load() || g.accepted != 1 || g.bytes != len(g.replies[mounts]) {
		t.Fatal("cumulative budget exceeded")
	}
}
