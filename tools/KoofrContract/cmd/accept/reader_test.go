package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync/atomic"
	"testing"
)

func sample() scope {
	return scope{"read", "user", "mount", "device", "/ocfd-lab-" + strings.Repeat("b", 32)}
}

func TestNoRejectedRequestReachesOrigin(t *testing.T) {
	var sent atomic.Int32
	srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { sent.Add(1) }))
	defer srv.Close()
	s := sample()
	path := "/api/v2/mounts/mount/files/list"
	for _, scope := range []string{"", "/", s.folder, s.folder + "/catalog2", s.folder + "/Catalog", s.folder + "/catalog/..", s.folder + "/catalog/../real", s.folder + "/%63atalog", s.folder + "/catalog%2fchild", s.folder + "/caKalog", s.folder + "/catalog\\child"} {
		gate := newReader(s, srv.URL, "private", srv.Client().Transport)
		gate.targets = gate.targets[2:]
		req, _ := http.NewRequest("GET", srv.URL, nil)
		req.URL.Opaque = path
		req.URL.RawQuery = "path=" + url.QueryEscape(scope)
		req.Header = http.Header{"Accept": {"application/json"}, "Authorization": {"private"}, "User-Agent": {"go koofrclient"}}
		if _, err := gate.RoundTrip(req); err == nil {
			t.Fatal("unexpected scope")
		}
	}
	for name, modify := range map[string]func(*http.Request){
		"mount":      func(r *http.Request) { r.URL.Opaque = "/api/v2/mounts/other/files/list" },
		"unknown":    func(r *http.Request) { r.URL.Opaque += "/download" },
		"alternate":  func(r *http.Request) { r.URL.Path = path },
		"double":     func(r *http.Request) { r.URL.RawQuery = strings.ReplaceAll(r.URL.RawQuery, "%2F", "%252F") },
		"duplicate":  func(r *http.Request) { r.URL.RawQuery += "&path=/" },
		"host":       func(r *http.Request) { r.Host = "elsewhere.invalid" },
		"credential": func(r *http.Request) { r.Header.Set("Authorization", "other") },
		"copy":       func(r *http.Request) { r.Method = "COPY"; r.Header.Set("Destination", "/other") },
		"move":       func(r *http.Request) { r.Method = "MOVE"; r.Header.Set("Destination", "/other") },
		"delete":     func(r *http.Request) { r.Method = "DELETE" },
		"range":      func(r *http.Request) { r.Header.Set("Range", "bytes=0-1") },
		"override":   func(r *http.Request) { r.Header.Set("X-HTTP-Method-Override", "PUT") },
		"body":       func(r *http.Request) { r.ContentLength = 1 },
		"raw":        func(r *http.Request) { r.URL.RawPath = "/other" },
	} {
		t.Run(name, func(t *testing.T) {
			gate := newReader(s, srv.URL, "private", srv.Client().Transport)
			gate.targets = gate.targets[2:]
			req, _ := http.NewRequest("GET", srv.URL, nil)
			req.URL.Opaque = path
			req.URL.RawQuery = "path=" + url.QueryEscape(s.folder+"/catalog")
			req.Header = http.Header{"Accept": {"application/json"}, "Authorization": {"private"}, "User-Agent": {"go koofrclient"}}
			copy := req.Clone(req.Context())
			modify(req)
			if _, err := gate.RoundTrip(req); err == nil {
				t.Fatal("accepted")
			}
			if _, err := gate.RoundTrip(copy); err == nil {
				t.Fatal("reused failed session")
			}
		})
	}
	if sent.Load() != 0 {
		t.Fatal("boundary crossed")
	}
}

func TestExactWire(t *testing.T) {
	for _, fault := range []string{"none", "redirect", "receipt", "wrong-user", "wrong-mount", "duplicate-field", "extra", "missing", "incomplete", "budget"} {
		t.Run(fault, func(t *testing.T) {
			s := sample()
			var calls atomic.Int32
			server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				n := calls.Add(1)
				if n > 3 || r.RequestURI != []string{"/api/v2/user", "/api/v2/mounts/mount", "/api/v2/mounts/mount/files/list?path=%2Focfd-lab-" + strings.Repeat("b", 32) + "%2Fcatalog"}[n-1] || r.Method != "GET" || r.ContentLength != 0 {
					t.Error("unexpected wire request")
					return
				}
				user, pw, ok := r.BasicAuth()
				if !ok || user != "synthetic.invalid" || pw != "fixture" {
					t.Error("identity mismatch")
				}
				w.Header().Set("Content-Type", "application/json")
				switch n {
				case 1:
					switch fault {
					case "redirect":
						http.Redirect(w, r, "/other", 307)
						return
					case "receipt":
						c, _, _ := w.(http.Hijacker).Hijack()
						c.Close()
						return
					case "wrong-user":
						fmt.Fprint(w, `{"id":"other","email":"synthetic.invalid"}`)
						return
					case "duplicate-field":
						fmt.Fprint(w, `{"id":"other","Id":"user","email":"synthetic.invalid"}`)
						return
					}
					fmt.Fprint(w, `{"id":"user","email":"synthetic.invalid"}`)
				case 2:
					if fault == "wrong-mount" {
						fmt.Fprint(w, `{"id":"other"}`)
						return
					}
					fmt.Fprint(w, `{"id":"mount","owner":{"id":"user"},"isPrimary":true,"isShared":false,"online":true,"type":"device","permissions":{"READ":true}}`)
				case 3:
					if fault == "budget" {
						fmt.Fprint(w, strings.Repeat(" ", (4<<20)+1))
						return
					}
					rows := []any{}
					add := func(k, p string) {
						rows = append(rows, map[string]any{"type": "file", "name": k, "size": len(p), "hash": digest(p)})
					}
					add("original", "fixture-a")
					if fault != "missing" {
						add("empty", "")
					}
					for i := 0; i < 1001; i++ {
						key := fmt.Sprintf("entry-%06d", i)
						add(key, key)
					}
					if fault == "extra" {
						add("other", "")
					}
					body := map[string]any{"files": rows}
					if fault == "incomplete" {
						body["next"] = "page"
					}
					json.NewEncoder(w).Encode(body)
				}
			}))
			defer server.Close()
			var b bytes.Buffer
			err := inspect(s, server.URL, server.Client().Transport, "synthetic.invalid", "fixture", &b)
			expected := int32(3)
			switch fault {
			case "redirect", "receipt", "wrong-user", "duplicate-field":
				expected = 1
			case "wrong-mount":
				expected = 2
			}
			if (err == nil) != (fault == "none") || calls.Load() != expected {
				t.Fatalf("unexpected outcome %v %v", err, calls.Load())
			}
			if strings.Contains(b.String(), s.folder) || strings.Contains(b.String(), "fixture") || strings.Contains(b.String(), "synthetic.invalid") {
				t.Error("private trace")
			}
		})
	}
}
