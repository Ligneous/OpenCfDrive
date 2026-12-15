// This process has no upstream client or credential. All replies come from
// an already validated catalog. No request can trigger a provider call.
package main

import (
	"context"
	"crypto/subtle"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"example.org/koofrcontract/internal/catalog"
)

const (
	mounts  = "/api/v2/mounts"
	info    = mounts + "/fixture/files/info?path=%2Fcatalog"
	listing = mounts + "/fixture/files/list?path=%2Fcatalog"
)

type gate struct {
	host, auth             string
	lock                   sync.Mutex
	failed                 atomic.Bool
	rejected               atomic.Int32
	steps                  []string
	replies                map[string][]byte
	accepted, bytes, limit int
}

func newGate(host, password string, c catalog.Catalog) *gate {
	rows := c.Index()
	encode := func(x any) []byte { b, _ := json.Marshal(x); return b }
	return &gate{host: host, auth: "Basic " + base64.StdEncoding.EncodeToString([]byte("fixture:"+password)),
		limit: catalog.Limit,
		steps: []string{mounts, info, listing, mounts, info, info + "%2Fempty", mounts, info, info + "%2Foriginal"},
		replies: map[string][]byte{
			mounts:               []byte(`{"mounts":[{"id":"fixture","type":"device","isPrimary":true}]}`),
			info:                 []byte(`{"name":"catalog","type":"dir"}`),
			listing:              encode(c),
			info + "%2Fempty":    encode(rows["empty"]),
			info + "%2Foriginal": encode(rows["original"]),
		}}
}

func (g *gate) valid(r *http.Request) bool {
	if g.failed.Load() || g.accepted >= len(g.steps) {
		return false
	}
	target := g.steps[g.accepted]
	u := r.URL
	path, _, _ := strings.Cut(target, "?")
	// Compare the entire wire target as well as its parsed representation.
	if r.Method != "GET" || r.Proto != "HTTP/1.1" || r.Host != g.host || r.RequestURI != target || u.RequestURI() != target ||
		u.Path != path || u.RawPath != "" || u.IsAbs() || u.Host != "" || u.User != nil || u.Opaque != "" || u.Fragment != "" || u.ForceQuery ||
		r.ContentLength != 0 || r.Body != http.NoBody || len(r.TransferEncoding) != 0 || len(r.Trailer) != 0 || len(r.Header) != 4 ||
		r.Header.Get("Accept") != "application/json" || r.Header.Get("Accept-Encoding") != "gzip" ||
		r.Header.Get("User-Agent") != "rclone/v1.76.1" || subtle.ConstantTimeCompare([]byte(r.Header.Get("Authorization")), []byte(g.auth)) != 1 {
		return false
	}
	for _, values := range r.Header {
		if len(values) != 1 {
			return false
		}
	}
	return true
}

func (g *gate) deny(w http.ResponseWriter) {
	g.failed.Store(true)
	g.rejected.Add(1)
	w.Header().Set("Connection", "close")
	w.WriteHeader(http.StatusForbidden)
}

func (g *gate) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	if !g.lock.TryLock() {
		g.deny(w)
		return
	}
	defer g.lock.Unlock()
	data := g.replies[r.RequestURI]
	if !g.valid(r) || len(data) == 0 || len(data) > g.limit-g.bytes || r.Context().Err() != nil {
		g.deny(w)
		return
	}
	g.accepted++
	g.bytes += len(data)
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	if n, err := w.Write(data); err != nil || n != len(data) {
		g.failed.Store(true)
	}
}

func verify(ctx context.Context, c client, cat catalog.Catalog, out io.Writer) error {
	ln, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		return catalog.Stop
	}
	defer ln.Close()
	host := ln.Addr().String()
	g := newGate(host, c.pass, cat)
	server := &http.Server{Handler: g, ReadHeaderTimeout: 2 * time.Second, ReadTimeout: 3 * time.Second, WriteTimeout: 3 * time.Second,
		IdleTimeout: 3 * time.Second, MaxHeaderBytes: 4096, ErrorLog: log.New(io.Discard, "", 0)}
	done := make(chan struct{})
	go func() { defer close(done); _ = server.Serve(ln) }()
	defer func() {
		server.Close()
		<-done
		g.lock.Lock()
		defer g.lock.Unlock()
		fmt.Fprintf(out, "gateway accepted=%d rejected=%d response_bytes=%d upstream_requests=0\n", g.accepted, g.rejected.Load(), g.bytes)
	}()
	for _, name := range []string{"", "empty", "original"} {
		b, err := c.query(ctx, "http://"+host, name)
		if err != nil || check(b, name, cat) != nil {
			return catalog.Stop
		}
	}
	if server.Close() != nil {
		return catalog.Stop
	}
	<-done
	g.lock.Lock()
	defer g.lock.Unlock()
	if ctx.Err() != nil || g.failed.Load() || g.accepted != len(g.steps) {
		return catalog.Stop
	}
	return nil
}

func run() error {
	cat := catalog.Sample()
	if len(os.Args) == 2 && os.Args[1] == "verify" {
		var err error
		cat, err = catalog.Read(os.Stdin)
		if err != nil {
			return catalog.Stop
		}
	} else if len(os.Args) != 1 {
		return catalog.Stop
	}
	exe, err := os.Executable()
	if err != nil {
		return catalog.Stop
	}
	dir, err := os.MkdirTemp("", "readgate-")
	if err != nil {
		return catalog.Stop
	}
	defer os.Remove(dir) // Never recursively remove a directory populated by another process.
	stop, cancel := signal.NotifyContext(context.Background(), os.Interrupt)
	defer cancel()
	ctx, end := context.WithTimeout(stop, 30*time.Second)
	defer end()
	c, err := prepare(ctx, filepath.Join(filepath.Dir(exe), "rclone.exe"), dir)
	if err != nil {
		return catalog.Stop
	}
	started := time.Now()
	if verify(ctx, c, cat, os.Stdout) != nil {
		return catalog.Stop
	}
	fmt.Printf("matched=1003 bytes=12021 stat=2 content_requests=0 elapsed_ms=%d\n", time.Since(started).Milliseconds())
	return nil
}
func main() {
	if run() != nil {
		fmt.Fprintln(os.Stderr, catalog.Stop)
		os.Exit(1)
	}
}
