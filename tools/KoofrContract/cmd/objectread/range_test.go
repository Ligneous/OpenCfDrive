//go:build rangeread

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync/atomic"
	"testing"

	"example.org/koofrcontract/internal/catalog"
)

type sampleTransport func(*http.Request) (*http.Response, error)

func (f sampleTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

var sampleGrant = grant{sampleScope, "fixture.invalid", "sample"}

func TestRangeGrant(t *testing.T) {
	g := grant{sampleScope, "owner@example.invalid", "sample"}
	image := strings.Repeat("b", 64)
	for _, plan := range []string{"probe", "series", "provide"} {
		bind := func(g grant) string { return g.rangeSeal(image, plan) }
		for _, marker := range []string{bind(g), g.sealFor(image), g.rangeSeal(strings.Repeat("a", 64), plan), g.rangeSeal(image, "probe"), g.rangeSeal(image, "series")} {
			frame, _ := json.Marshal(map[string]string{"email": g.email, "user": g.user, "mount": g.mount, "root": g.folder, "password": g.password, "scope": marker})
			got, ok := parseBoundGrant(bytes.NewReader(frame), image, bind)
			if ok != (marker == bind(g)) || ok && got != g {
				t.Fatal("seal isolation")
			}
		}
	}
	for _, args := range [][]string{{"capture"}, {"--authorized-metadata"}, {"--authorized-probe", "--url"}, {"--authorized-series", "another"}, {"scope"}, {"download"}} {
		if o := rangeEntry(args); o.result != "input" || o.calls+o.content != 0 {
			t.Fatal("unexpected invocation")
		}
	}
	for _, plan := range []string{"", "content", "series ", "metadata", "probe/other"} {
		if o := runRanges(context.Background(), sampleGrant, plan, &rangeFixture{}); o.result != "input" || o.calls+o.content != 0 {
			t.Fatal("unexpected plan")
		}
	}
	tr := transport()
	if tr.Proxy != nil || !tr.DisableCompression || !tr.DisableKeepAlives || tr.MaxConnsPerHost != 1 ||
		tr.TLSClientConfig.InsecureSkipVerify || tr.MaxResponseHeaderBytes != 16384 {
		t.Fatal("transport was loosened")
	}
}

func TestExactRangeRequestBeforeDispatch(t *testing.T) {
	_, parts := rangePlan("probe")
	part := parts[0]
	g := sampleGrant
	target := origin + part.target(g.scope)
	request := func(route string) *http.Request {
		req, err := http.NewRequest("GET", route, nil)
		if err != nil {
			t.Fatal("bad test")
		}
		req.SetBasicAuth(g.email, g.password)
		req.Header.Set("User-Agent", "go koofrclient")
		req.Header.Set("Accept-Encoding", "identity")
		req.Header.Set("Range", "bytes=1-2")
		return req
	}
	if !part.permits(request(target), g) {
		t.Fatal("fixed route refused")
	}
	for _, bad := range []string{target + "&other=1", target + "&path=original", target + "#extra", target + "-neighbor",
		strings.Replace(target, "native", "foreign", 1), strings.Replace(target, "original", "replacement", 1),
		strings.Replace(target, "catalog", "catalog-other", 1), strings.Replace(target, "catalog", "..", 1),
		strings.Replace(target, "%2F", "%252F", 1), strings.Replace(target, "%2F", "/", 1),
		strings.Replace(target, "get?", "put?", 1), strings.Replace(target, "app.koofr.net", "other.invalid", 1),
		strings.Replace(target, "https:", "http:", 1)} {
		if part.permits(request(bad), g) {
			t.Fatal("bad target")
		}
	}
	for _, change := range []func(*http.Request){
		func(r *http.Request) { r.Header.Set("Range", "bytes=0-8") },
		func(r *http.Request) { r.Header.Add("Range", "bytes=0-1") },
		func(r *http.Request) { r.Header.Del("Range") },
		func(r *http.Request) { r.Header.Add("Cookie", "sample") },
		func(r *http.Request) { r.Header.Set("Accept-Encoding", "gzip") },
		func(r *http.Request) { r.Method = "PUT" },
		func(r *http.Request) { r.SetBasicAuth("other", "other") },
		func(r *http.Request) { r.Body = io.NopCloser(strings.NewReader("x")) },
		func(r *http.Request) { r.RequestURI = "https://other.invalid/" },
		func(r *http.Request) { r.Host = "other.invalid" },
	} {
		req := request(target)
		change(req)
		if part.permits(req, g) {
			t.Fatal("invalid request")
		}
	}
}

// Test-only origin substitution after the production checks have run. Count
// actual TLS requests independently from the collector's transport counters.
func TestRangeTLS(t *testing.T) {
	for _, tc := range []struct {
		fault, plan, result  string
		n, content, received int
	}{
		{"ok", "probe", "ok", 7, 1, 2}, {"series", "series", "ok", 14, 6, 17},
		{"single", "provide", "ok", 7, 1, 9},
		{"changed", "provide", "changed", 7, 1, 9},
		{"id-changed", "provide", "changed", 6, 1, 9},
		{"redirect", "provide", "status", 5, 1, 0},
		{"wrong-bytes", "provide", "body", 5, 1, 9},
		{"foreign-member", "provide", "listing", 3, 0, 0},
		{"user", "probe", "scope", 1, 0, 0}, {"mount", "probe", "scope", 2, 0, 0},
		{"foreign-member", "probe", "listing", 3, 0, 0}, {"missing-hash", "probe", "object", 4, 0, 0},
		{"wrong-path", "probe", "object", 4, 0, 0}, {"redirect", "probe", "status", 5, 1, 0},
		{"ignored", "probe", "status", 5, 1, 0}, {"forbidden", "probe", "auth", 5, 1, 0},
		{"offset", "probe", "interval", 5, 1, 0}, {"total", "probe", "interval", 5, 1, 0},
		{"encoding", "probe", "headers", 5, 1, 0}, {"wrong-bytes", "probe", "body", 5, 1, 2},
		{"replaced", "probe", "object", 6, 1, 2}, {"id-changed", "probe", "changed", 6, 1, 2},
		{"path-changed", "probe", "changed", 6, 1, 2}, {"changed", "probe", "changed", 7, 1, 2},
		{"full-reply-changed", "series", "body", 10, 5, 17}, {"empty-overflow", "series", "length", 11, 6, 17},
		{"empty-replaced", "series", "object", 12, 6, 17}, {"series-drift", "series", "changed", 14, 6, 17},
	} {
		t.Run(tc.fault, func(t *testing.T) {
			var hits atomic.Int32
			var content atomic.Int32
			var upstream rangeFixture
			srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				i := int(hits.Add(1))
				user, pwd, ok := r.BasicAuth()
				if !ok || user != sampleGrant.email || pwd != sampleGrant.password || i > tc.n || r.Method != "GET" || r.ContentLength != 0 {
					t.Error("unexpected request")
					w.WriteHeader(400)
					return
				}
				r.Body = nil
				if strings.HasPrefix(r.URL.Path, "/content/") {
					n := int(content.Add(1))
					want := []string{"bytes=1-2"}
					if tc.plan == "provide" {
						want = []string{""}
					}
					if tc.plan == "series" {
						want = []string{"bytes=0-1", "bytes=3-4", "bytes=7-8", "bytes=3-4", "", ""}
					}
					object := "original"
					if n == 6 {
						object = "empty"
					}
					if n > len(want) || r.Header.Get("Range") != want[n-1] || r.Header.Get("Accept-Encoding") != "identity" ||
						r.URL.Query().Get("path") != sampleScope.folder+"/catalog/"+object {
						t.Error("bad content plan")
						w.WriteHeader(403)
						return
					}
				}
				res, err := upstream.RoundTrip(r)
				if err != nil {
					t.Error("bad route")
					w.WriteHeader(403)
					return
				}
				defer res.Body.Close()
				raw, _ := io.ReadAll(res.Body)
				for k, v := range res.Header {
					w.Header()[k] = v
				}
				switch {
				case tc.fault == "user" && i == 1, tc.fault == "mount" && i == 2:
					raw = []byte("{}")
				case tc.fault == "foreign-member" && i == 3:
					raw = bytes.Replace(raw, []byte("original"), []byte("replacement"), 1)
				case (tc.fault == "changed" || tc.fault == "series-drift") && i == tc.n:
					raw = bytes.Replace(raw, []byte("1700000000124"), []byte("1700000000129"), 1)
				case tc.fault == "missing-hash" && i == 4:
					raw = bytes.Replace(raw, []byte("hash"), []byte("unknown"), 1)
				case tc.fault == "wrong-path" && i == 4:
					raw = append([]byte("{\"path\":\"/private-marker\","), raw[1:]...)
				case tc.fault == "redirect" && i == 5:
					w.Header().Set("Location", "https://other.invalid/private-marker")
					res.StatusCode = 302
				case tc.fault == "ignored" && i == 5:
					res.StatusCode = 200
					w.Header().Del("Content-Range")
					raw = []byte("fixture-a")
					w.Header().Set("Content-Length", "9")
				case tc.fault == "forbidden" && i == 5:
					res.StatusCode = 403
				case tc.fault == "offset" && i == 5:
					w.Header().Set("Content-Range", "bytes 0-1/9")
				case tc.fault == "total" && i == 5:
					w.Header().Set("Content-Range", "bytes 1-2/10")
				case tc.fault == "encoding" && i == 5:
					w.Header().Set("Content-Encoding", "gzip")
				case tc.fault == "wrong-bytes" && i == 5, tc.fault == "full-reply-changed" && i == 10:
					raw[0] ^= 1
				case tc.fault == "replaced" && i == 6, tc.fault == "empty-replaced" && i == 12:
					raw = bytes.Replace(raw, []byte("modified"), []byte("unknown"), 1)
				case tc.fault == "id-changed" && (i == 4 || i == 6):
					raw = append([]byte("{\"id\":"+strconv.Itoa(i)+","), raw[1:]...)
				case tc.fault == "path-changed" && i == 6:
					raw = append([]byte("{\"path\":\""+sampleScope.folder+"/catalog/original\","), raw[1:]...)
				case tc.fault == "empty-overflow" && i == 11:
					w.Header().Set("Content-Length", "1")
					raw = []byte("x")
				}
				w.WriteHeader(res.StatusCode)
				_, _ = w.Write(raw)
			}))
			defer srv.Close()
			tr := transport()
			tr.TLSClientConfig.RootCAs = srv.Client().Transport.(*http.Transport).TLSClientConfig.RootCAs
			defer tr.CloseIdleConnections()
			bridge := sampleTransport(func(req *http.Request) (*http.Response, error) {
				test, err := http.NewRequestWithContext(req.Context(), req.Method, srv.URL+req.URL.RequestURI(), nil)
				if err != nil {
					return nil, catalog.Stop
				}
				test.Header = req.Header.Clone()
				return tr.RoundTrip(test)
			})
			o := runRanges(context.Background(), sampleGrant, tc.plan, bridge)
			var buf bytes.Buffer
			o.print(&buf)
			var wire bytes.Buffer
			o.emit(&wire)
			want := buf.String()
			if tc.plan == "provide" && tc.result == "ok" {
				want += "fixture-a"
			}
			if wire.String() != want {
				t.Fatal("wrong private frame")
			}
			if o.result != tc.result || o.calls+o.content != tc.n || o.content != tc.content || o.received != tc.received ||
				int(hits.Load()) != tc.n || int(content.Load()) != tc.content {
				t.Fatalf("unexpected sequence hits=%d content=%d %s", hits.Load(), content.Load(), buf.String())
			}
			for _, bad := range []string{"private-marker", sampleGrant.email, sampleGrant.folder, "fixture-a", "original", "ix", "Authorization"} {
				if strings.Contains(buf.String(), bad) {
					t.Fatal("unexpected disclosure")
				}
			}
		})
	}
}

func TestRangeInterruptionsAndFraming(t *testing.T) {
	for _, tc := range []struct {
		fault, result string
		received      int
	}{
		{"truncated", "length", 1}, {"surplus", "length", 3}, {"multipart", "headers", 0}, {"duplicate", "interval", 0},
		{"no-length", "length", 0}, {"trailer", "headers", 0}, {"disconnect", "network", 0}, {"timeout", "timeout", 0},
		{"cancel", "network", 0},
	} {
		t.Run(tc.fault, func(t *testing.T) {
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			hits := 0
			tr := sampleTransport(func(req *http.Request) (*http.Response, error) {
				hits++
				res, err := (&rangeFixture{}).RoundTrip(req)
				if hits != 5 || err != nil {
					return res, err
				}
				switch tc.fault {
				case "truncated":
					res.Body = io.NopCloser(strings.NewReader("i"))
				case "surplus":
					res.Body = io.NopCloser(strings.NewReader("ixplus"))
				case "multipart":
					res.Header.Set("Content-Type", "multipart/byteranges")
				case "duplicate":
					res.Header.Add("Content-Range", "bytes 1-2/9")
				case "no-length":
					res.Header.Del("Content-Length")
				case "trailer":
					res.Trailer = http.Header{"Unexpected": {"value"}}
				case "disconnect":
					return nil, errors.New("unexpected private-marker")
				case "timeout":
					return nil, context.DeadlineExceeded
				case "cancel":
					cancel()
					return nil, ctx.Err()
				}
				return res, nil
			})
			o := runRanges(ctx, sampleGrant, "probe", tr)
			if hits != 5 || o.result != tc.result || o.received != tc.received || o.content != 1 {
				t.Fatalf("unexpected stop hits=%d kind=%s received=%d", hits, o.result, o.received)
			}
		})
	}
}
