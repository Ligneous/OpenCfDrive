package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"example.org/koofrcontract/internal/catalog"
)

var sampleScope = scope{"sample", "native", "/ocfd-lab-" + strings.Repeat("a", 32)}

type wire struct{ server *httptest.Server }

func (w wire) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.URL.Scheme != "https" || r.URL.Host != "app.koofr.net" || r.Host != r.URL.Host || r.URL.User != nil || r.Method != "GET" || r.Body != nil ||
		len(r.Header) != 3 || r.Header.Get("Accept") != "application/json" || r.Header.Get("User-Agent") != "go koofrclient" {
		return nil, catalog.Stop
	}
	test, err := http.NewRequestWithContext(r.Context(), r.Method, w.server.URL+r.URL.RequestURI(), nil)
	if err != nil {
		return nil, err
	}
	test.Header = r.Header.Clone()
	tr := transport()
	tr.TLSClientConfig.RootCAs = w.server.Client().Transport.(*http.Transport).TLSClientConfig.RootCAs
	return tr.RoundTrip(test)
}

func TestOfflineAndGrants(t *testing.T) {
	var out bytes.Buffer
	if run(nil, strings.NewReader(""), &out) != nil || !strings.Contains(out.String(), summary) {
		t.Fatal("offline")
	}
	s := sampleScope
	scopeInput := strings.Join([]string{s.user, s.mount, s.folder, ""}, "\n")
	out.Reset()
	if run([]string{"scope"}, strings.NewReader(scopeInput), &out) != nil || out.String() != s.seal()+"\n" || len(s.seal()) != 64 {
		t.Fatal("grant")
	}
	for _, input := range []string{scopeInput, scopeInput + "READ " + s.seal() + "\n", scopeInput + confirmation + " " + (scope{s.user, s.mount + "-neighbor", s.folder}).seal() + "\n", scopeInput + confirmation + " " + s.seal() + "\nfixture.invalid\nsample\nextra\n"} {
		out.Reset()
		if run([]string{"capture"}, strings.NewReader(input), &out) == nil || out.Len() != 0 {
			t.Fatal("invalid scope accepted")
		}
	}
	// Never present a usable live grant in any test, even to a locked build.
	for _, mode := range []string{"upload", "read", "verify", "url", "delete", "list"} {
		if run([]string{mode}, strings.NewReader(""), &out) == nil {
			t.Fatal("unexpected mode")
		}
	}
}

func TestFixedGetsOnly(t *testing.T) {
	expected := int32(6)
	if diagnostic {
		expected = 4
	}
	if int32(len(sampleScope.targets())) != expected {
		t.Fatal("target count")
	}
	faults := []struct {
		kind string
		sent int32
	}{
		{"ok", expected}, {"cancel", 0}, {"user", 1}, {"duplicate", 1}, {"owner", 2}, {"mount", 2}, {"shared", 2}, {"origin", 2}, {"permissions", 2},
		{"extra", 3}, {"omission", 3}, {"path", 4}, {"null-path", 4}, {"missing-path", 4}, {"missing-size", 4}, {"wrong-type", 4}, {"case", 4},
		{"hash", 4}, {"modified", 4}, {"wrong-name", 4}, {"duplicate-path", 4}, {"string-size", 4}, {"empty", 4}, {"oversize", 4}, {"denied", 4},
		{"redirect", 4}, {"range", 4}, {"wrong-media", 4}, {"unexpected-link", 4}, {"canceled", 4}, {"lost", 4},
	}
	if !diagnostic {
		faults = append(faults, []struct {
			kind string
			sent int32
		}{
			{"original", 5}, {"changed", 6}, {"duplicate-entry", 6}, {"missing", 6}, {"page", 6}, {"reordered", 6},
		}...)
	}
	for _, fault := range faults {
		t.Run(fault.kind, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			if fault.kind == "cancel" {
				cancel()
			}
			var count atomic.Int32
			srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				i := count.Add(1)
				user, pass, ok := r.BasicAuth()
				if !ok || user != "fixture.invalid" || pass != "secret" || r.ContentLength != 0 || r.Header.Get("Range") != "" || r.Method != "GET" {
					t.Error("unexpected wire headers")
					w.WriteHeader(400)
					return
				}
				// The offline fixture independently matches every exact wire target.
				response, err := (&fixture{index: int(i - 1)}).RoundTrip(&http.Request{Method: r.Method, URL: r.URL})
				if err != nil || r.RequestURI != r.URL.RequestURI() {
					t.Error("unexpected route")
					w.WriteHeader(400)
					return
				}
				b, _ := io.ReadAll(response.Body)
				response.Body.Close()
				f := parse(b)
				w.Header().Set("Content-Type", "application/json")
				switch i {
				case 1:
					if fault.kind == "user" {
						delete(f, "id")
					}
					if fault.kind == "duplicate" {
						b = append([]byte(`{"ID":"sample",`), b[1:]...)
						f = nil
					}
				case 2:
					switch fault.kind {
					case "owner", "permissions":
						delete(f, fault.kind)
					case "mount":
						f["id"] = []byte(`"other"`)
					case "origin":
						f["origin"] = []byte(`"other"`)
					case "shared":
						f["isShared"] = []byte("true")
					}
				case 3:
					if fault.kind == "extra" {
						f["next"] = []byte("false")
					}
					if fault.kind == "omission" {
						f["files"] = []byte("[]")
					}
				case 4:
					switch fault.kind {
					case "path":
						f["path"] = []byte(`"/other/catalog/empty"`)
					case "null-path":
						f["path"] = []byte("null")
					case "missing-path":
						delete(f, "path")
					case "missing-size":
						delete(f, "size")
					case "wrong-type":
						f["type"] = []byte(`"directory"`)
					case "case":
						f["Size"] = f["size"]
						delete(f, "size")
					case "hash":
						f["hash"] = []byte(`"00000000000000000000000000000000"`)
					case "modified":
						f["modified"] = []byte("1700000000124")
					case "wrong-name":
						f["name"] = []byte(`"original"`)
					case "duplicate-path":
						f["Path"] = f["path"]
					case "string-size":
						f["size"] = []byte(`"0"`)
					case "empty":
						f = nil
						b = nil
					case "oversize":
						f = nil
						b = bytes.Repeat([]byte(" "), 16385)
					case "denied":
						w.WriteHeader(403)
						return
					case "redirect":
						http.Redirect(w, r, "/other", 302)
						return
					case "range":
						w.Header().Set("Content-Range", "bytes 0-1/2")
					case "wrong-media":
						w.Header().Set("Content-Type", "text/plain")
					case "unexpected-link":
						w.Header().Set("Link", "next")
					case "canceled":
						cancel()
						return
					case "lost":
						panic(http.ErrAbortHandler)
					}
				case 5:
					if fault.kind == "original" {
						f["size"] = []byte("0")
					}
				case 6:
					c := catalog.Sample()
					switch fault.kind {
					case "changed":
						c.Files[999].Modified++
					case "duplicate-entry":
						c.Files[23] = c.Files[0]
					case "missing":
						c.Files = c.Files[:catalog.Count-1]
					case "page":
						f["next"] = []byte("true")
					case "reordered":
						c.Files[7], c.Files[899] = c.Files[899], c.Files[7]
					}
					f["files"], _ = json.Marshal(c.Files)
				}
				if f != nil {
					b, _ = json.Marshal(f)
				}
				w.Write(b)
			}))
			defer srv.Close()
			var out bytes.Buffer
			err := capture(ctx, sampleScope, "fixture.invalid", "secret", wire{srv}, &out)
			want := fault.kind == "ok" || fault.kind == "reordered"
			if diagnostic && (fault.kind == "ok" || fault.kind == "missing-path") {
				if strings.Count(out.String(), "field=") != 6 || count.Load() != 4 || (fault.kind == "missing-path" && !strings.Contains(out.String(), "field=path json=missing")) {
					t.Fatal("diagnostic boundary")
				}
			}
			if count.Load() != fault.sent || (err == nil) != want || strings.Contains(out.String(), summary) != want {
				t.Fatalf("invalid disposition count=%d", count.Load())
			}
			for _, v := range []string{"secret", "fixture.invalid", "Basic", "native", "sample", sampleScope.folder, "entry-"} {
				if strings.Contains(out.String(), v) {
					t.Fatal("audit leak")
				}
			}
		})
	}
}

func TestInvalidScopeNoRequest(t *testing.T) {
	var calls atomic.Int32
	srv := httptest.NewTLSServer(http.HandlerFunc(func(http.ResponseWriter, *http.Request) { calls.Add(1) }))
	defer srv.Close()
	for _, suffix := range []string{"/..", "%2F", "%252e", "/other", "/catalog", "?path=", "#", "-neighbor", " ", "\n", ":", "а"} {
		for n := range 3 {
			if suffix == "-neighbor" && n != 2 {
				continue
			} // This is a valid ID suffix, but cannot widen a directory.
			s := sampleScope
			v := []*string{&s.user, &s.mount, &s.folder}[n]
			*v += suffix
			if capture(context.Background(), s, "fixture.invalid", "secret", wire{srv}, io.Discard) == nil || calls.Load() != 0 {
				t.Fatal(fmt.Sprint("scope check ", n))
			}
		}
	}
}
