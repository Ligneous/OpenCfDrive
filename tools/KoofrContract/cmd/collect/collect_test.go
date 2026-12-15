package main

import (
	"bytes"
	"context"
	"encoding/json"

	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"

	"example.org/koofrcontract/internal/catalog"
)

// Replace the wire only in this test. The target and headers are checked
// before sending a rebuilt request to an independent TLS recorder.
type wire struct{ server *httptest.Server }

func (w wire) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.URL.Scheme != "https" || r.URL.Host != "app.koofr.net" || r.Host != r.URL.Host || r.URL.User != nil || r.Body != nil || len(r.Header) != 3 {
		return nil, catalog.Stop
	}
	test, err := http.NewRequestWithContext(r.Context(), r.Method, w.server.URL+r.URL.RequestURI(), nil)
	if err != nil {
		return nil, err
	}
	test.Header = r.Header.Clone()
	return w.server.Client().Transport.RoundTrip(test)
}
func TestCapture(t *testing.T) {
	s := scope{"sample", "native", "/ocfd-lab-" + strings.Repeat("b", 32)}
	for _, fault := range []string{"ok", "identity", "owner", "mount", "origin", "onedrive", "shared", "offline", "permission", "denied", "redirect", "limit", "duplicate", "incomplete", "hash", "missing", "duplicate-file", "path", "time", "canceled", "invalid-scope"} {
		t.Run(fault, func(t *testing.T) {
			ctx, cancel := context.WithCancel(context.Background())
			defer cancel()
			var calls, total atomic.Int64
			srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				n := calls.Add(1)
				paths := []string{"/api/v2/user", "/api/v2/mounts/native", "/api/v2/mounts/native/files/list?path=%2F" + s.folder[1:] + "%2Fcatalog"}
				email, pw, ok := r.BasicAuth()
				if n > 3 || r.RequestURI != paths[n-1] || r.Method != "GET" || r.ContentLength != 0 || !ok || email != "sample.invalid" || pw != "private" ||
					r.Header.Get("Range") != "" || r.Header.Get("Accept") != "application/json" {
					t.Error("wrong wire request")
					w.WriteHeader(400)
					return
				}
				w.Header().Set("Content-Type", "application/json")
				var data []byte
				switch n {
				case 1:
					data = []byte(`{"id":"sample","email":"sample.invalid"}`)
					switch fault {
					case "identity":
						data = []byte(`{"id":"other","email":"sample.invalid"}`)
					case "duplicate":
						data = []byte(`{"id":"other","ID":"sample","email":"sample.invalid"}`)
					case "redirect":
						http.Redirect(w, r, "/other", 302)
						return
					case "denied":
						w.WriteHeader(403)
						return
					case "limit":
						data = bytes.Repeat([]byte(" "), 16385)
					}
				case 2:
					fields := map[string]any{"id": "native", "type": "device", "origin": "hosted", "online": true, "isShared": false, "isPrimary": true, "permissions": map[string]bool{"READ": true}, "owner": map[string]string{"id": "sample"}}
					switch fault {
					case "owner":
						fields["owner"] = map[string]string{"id": "other"}
					case "mount":
						fields["id"] = "other"
					case "origin":
						fields["origin"] = "external"
					case "onedrive":
						fields["type"] = "onedrive"
					case "shared":
						fields["isShared"] = true
					case "offline":
						fields["online"] = false
					case "permission":
						delete(fields, "permissions")
					}
					data, _ = json.Marshal(fields)
				case 3:
					c := catalog.Sample()
					switch fault {
					case "hash":
						c.Files[0].Hash = ""
					case "time":
						c.Files[1].Modified = 0
					case "missing":
						c.Files = c.Files[1:]
					case "duplicate-file":
						c.Files[0] = c.Files[1]
					}
					doc := map[string]any{"files": c.Files}
					if fault == "incomplete" {
						doc["next"] = "more"
					}
					data, _ = json.Marshal(doc)
					if fault == "path" {
						data = bytes.Replace(data, []byte(`"name":"empty"`), []byte(`"path":"/other","name":"empty"`), 1)
					}
				}
				total.Add(int64(len(data)))
				w.Write(data)
			}))
			defer srv.Close()
			var trace bytes.Buffer
			input := s
			if fault == "invalid-scope" {
				input.folder += "/.."
			}
			if fault == "canceled" {
				cancel()
			}
			cat, e := capture(ctx, input, "sample.invalid", "private", wire{srv}, &trace)
			want := int64(3)
			switch fault {
			case "invalid-scope", "canceled":
				want = 0
			case "identity", "duplicate", "redirect", "denied", "limit":
				want = 1
			case "owner", "mount", "origin", "onedrive", "shared", "offline", "permission":
				want = 2
			}
			if calls.Load() != want || (e == nil) != (fault == "ok") {
				t.Fatalf("unexpected disposition calls=%d", calls.Load())
			}
			for _, secret := range []string{"private", "native", "sample", s.folder, "Basic", "entry-"} {
				if strings.Contains(trace.String(), secret) {
					t.Fatal("leak")
				}
			}
			if e == nil {
				data, _ := json.Marshal(cat)
				if len(cat.Files) != catalog.Count || bytes.Contains(data, []byte("sample")) {
					t.Fatal("unsafe projection")
				}
				t.Logf("accepted=3 rejected=0 upstream=%d request_bytes=0 response_bytes=%d", calls.Load(), total.Load())
			}
		})
	}
}

func TestGrant(t *testing.T) {
	s := scope{"u", "m", "/ocfd-lab-" + strings.Repeat("f", 32)}
	if !s.valid() || len(s.seal()) != 64 {
		t.Fatal("scope")
	}
	for _, a := range []string{"..", "x/y", "x%2fy", "?path=/", " x", "a.b", "other:mount"} {
		if (scope{s.user, a, s.folder}).valid() {
			t.Fatal("bad ID")
		}
	}
	for _, tail := range []string{"/", "/catalog", "/..", "-other", "%252f", "?x=1"} {
		if (scope{s.user, s.mount, s.folder + tail}).valid() {
			t.Fatal("bad scope")
		}
	}
}
