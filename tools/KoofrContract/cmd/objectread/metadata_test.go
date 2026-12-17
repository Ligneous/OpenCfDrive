//go:build metaread

package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"example.org/koofrcontract/internal/catalog"
)

func TestMetadataEntryRequiresDistinctPinnedInputs(t *testing.T) {
	if o := automated(nil); o.result != "ok" || o.paths != [2]string{"target", "server"} || o.calls != 6 {
		t.Fatal("offline sample")
	}
	for _, mode := range []string{"capture", "scope", "read", "--url", "--authorized-metadata "} {
		if o := automated([]string{mode}); o.result != "input" || o.calls != 0 {
			t.Fatal("mode accepted")
		}
	}
	g := grant{sampleScope, "owner@example.invalid", "synthetic"}
	image := strings.Repeat("a", 64)
	frame := func() map[string]string {
		return map[string]string{"email": g.email, "user": g.user, "mount": g.mount, "root": g.folder, "password": g.password, "scope": g.sealFor(image)}
	}
	b, _ := json.Marshal(frame())
	if v, ok := parseGrant(bytes.NewReader(b), image); !ok || v != g {
		t.Fatal("invalid binding")
	}
	var tampered [][]byte
	for _, k := range []string{"email", "user", "mount", "root", "scope", "endpoint"} {
		f := frame()
		f[k] += "-another"
		raw, _ := json.Marshal(f)
		tampered = append(tampered, raw)
	}
	tampered = append(tampered, append([]byte("{\"Password\":\"extra\","), b[1:]...), append(b, '{', '}'), append(bytes.Repeat([]byte(" "), 4096), b...))
	for _, raw := range tampered {
		if _, ok := parseGrant(bytes.NewReader(raw), image); ok {
			t.Fatal("tampered input")
		}
	}
	if _, ok := parseGrant(bytes.NewReader(b), strings.Repeat("b", 64)); ok {
		t.Fatal("changed image")
	}
	for _, root := range []string{"/", "/..", "%2f", "%252f", "/catalog", "?a", "-neighbor", "\\other"} {
		s := g
		s.folder += root
		f := frame()
		f["root"] = s.folder
		f["scope"] = s.sealFor(image)
		raw, _ := json.Marshal(f)
		if _, ok := parseGrant(bytes.NewReader(raw), image); ok {
			t.Fatal("invalid root")
		}
	}
}

func TestMetadataAllowlistBeforeSend(t *testing.T) {
	var hits atomic.Int32
	srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { hits.Add(1) }))
	defer srv.Close()
	o := blank()
	o.calls = 3
	g := sampleScope
	m := metered{wire{srv}, g.targets(), &o}
	target := origin + g.targets()[3]
	for _, bad := range []string{
		target + "&path=other", target + "&more=1", target + "#extra", target + "-neighbor",
		origin + g.targets()[4], origin + g.targets()[0], strings.Replace(target, "empty", "%65mpty", 1),
		strings.Replace(target, "%2F", "%252F", 1), strings.Replace(target, "%2F", "/", 1),
		strings.Replace(target, "native", "other", 1), strings.Replace(target, "catalog", "folder", 1),
		strings.Replace(target, "empty", "../empty", 1), strings.Replace(target, "info?", "get?", 1),
		strings.Replace(target, "https:", "http:", 1), strings.Replace(target, "app.koofr.net", "peer.invalid", 1),
	} {
		r, err := http.NewRequest("GET", bad, nil)
		if err != nil {
			t.Fatal("bad test")
		}
		r.SetBasicAuth("fixture.invalid", "synthetic")
		r.Header.Set("User-Agent", "go koofrclient")
		r.Header.Set("Accept", "application/json")
		if _, err := m.RoundTrip(r); err == nil {
			t.Fatal("invalid route")
		}
	}
	if hits.Load() != 0 || o.calls != 3 {
		t.Fatal("request escaped")
	}
}

func TestBoundEvidenceOverSyntheticTLS(t *testing.T) {
	for _, tc := range []struct {
		name, result string
		n            int
	}{
		{"mixed", "ok", 6}, {"both-present", "ok", 6}, {"both-absent", "ok", 6},
		{"user", "scope", 1}, {"denied", "auth", 1}, {"expired", "auth", 2}, {"name", "scope", 2},
		{"foreign-owner", "scope", 2}, {"third-party", "scope", 2}, {"mount", "scope", 2}, {"offline", "scope", 2},
		{"listing-path", "listing", 3}, {"duplicate", "listing", 3}, {"case", "listing", 3}, {"unicode", "listing", 3},
		{"seconds", "listing", 3}, {"alias", "object", 4}, {"null", "object", 4}, {"wrong-type", "object", 4},
		{"same-content-elsewhere", "object", 4}, {"basename", "object", 4}, {"encoded", "object", 4}, {"double", "object", 4},
		{"hash", "object", 4}, {"size", "object", 4}, {"modified", "object", 4}, {"type", "object", 4}, {"replacement", "changed", 4},
		{"redirect", "protocol", 4}, {"truncated", "network", 4}, {"oversize", "protocol", 4}, {"lost", "network", 4},
		{"moved", "object", 5}, {"wrong-name", "object", 5}, {"same-bytes-new-path", "object", 5},
		{"membership", "listing", 6}, {"replaced", "changed", 6}, {"version", "changed", 6}, {"cumulative", "protocol", 6},
	} {
		t.Run(tc.name, func(t *testing.T) {
			var sent atomic.Int32
			g := grant{sampleScope, "fixture.invalid", "synthetic"}
			srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				idx := int(sent.Add(1))
				if idx > tc.n {
					t.Error("extra request")
					w.WriteHeader(400)
					return
				}
				email, pw, ok := r.BasicAuth()
				if !ok || email != g.email || pw != g.password || r.ContentLength != 0 || r.Header.Get("Range") != "" {
					t.Error("invalid headers")
				}
				res, err := (&offlineMetadata{fixture{idx - 1}}).RoundTrip(&http.Request{Method: r.Method, URL: r.URL})
				if err != nil || r.RequestURI != r.URL.RequestURI() {
					t.Error("unexpected route")
					w.WriteHeader(400)
					return
				}
				data, _ := io.ReadAll(res.Body)
				res.Body.Close()
				f := parse(data)
				w.Header().Set("Content-Type", "application/json")
				switch idx {
				case 1:
					if tc.name == "user" {
						delete(f, "id")
					}
					if tc.name == "denied" {
						w.WriteHeader(401)
						return
					}
				case 2:
					switch tc.name {
					case "expired":
						w.WriteHeader(403)
						return
					case "name":
						f["name"] = []byte("\"different\"")
					case "mount":
						f["id"] = []byte("\"other\"")
					case "third-party":
						f["origin"] = []byte("\"another\"")
					case "offline":
						f["online"] = []byte("false")
					case "foreign-owner":
						delete(f, "owner")
					}
				case 3, 6:
					var rows []fields
					json.Unmarshal(f["files"], &rows)
					if idx == 3 {
						switch tc.name {
						case "duplicate":
							rows[2] = rows[3]
						case "case":
							rows[2]["name"] = []byte("\"EMPTY\"")
						case "unicode":
							rows[2]["name"] = []byte("\"A\\u030A\"")
							rows[3]["name"] = []byte("\"\\u00C5\"")
						case "seconds":
							rows[2]["modified"] = []byte("1700000000")
						case "replacement":
							rows[0]["id"] = []byte("\"a\"")
						case "listing-path":
							rows[0]["path"] = []byte("null")
						}
					} else {
						switch tc.name {
						case "membership":
							rows = rows[:len(rows)-1]
						case "version":
							rows[250]["version"] = []byte("7")
						case "replaced":
							rows[0]["modified"] = []byte("1700000000222")
						}
					}
					f["files"], _ = json.Marshal(rows)
				case 4:
					switch tc.name {
					case "both-present":
						f["path"], _ = json.Marshal(g.folder + "/catalog/empty")
					case "alias":
						f["Path"] = []byte("\"unexpected\"")
					case "null":
						f["path"] = []byte("null")
					case "wrong-type":
						f["path"] = []byte("false")
					case "same-content-elsewhere":
						f["path"], _ = json.Marshal(g.folder + "/sibling/empty")
					case "basename":
						f["path"] = []byte("\"empty\"")
					case "encoded":
						f["path"], _ = json.Marshal(g.folder + "/catalog/%65mpty")
					case "double":
						f["path"], _ = json.Marshal(g.folder + "/catalog/%2565mpty")
					case "hash":
						f["hash"] = []byte("\"private-hash\"")
					case "size":
						f["size"] = []byte("1")
					case "modified":
						f["modified"] = []byte("1700000000")
					case "type":
						f["type"] = []byte("\"directory\"")
					case "replacement":
						f["id"] = []byte("\"b\"")
					case "redirect":
						http.Redirect(w, r, "/other", 302)
						return
					case "truncated":
						w.Header().Set("Content-Length", "900")
						w.Write(data)
						return
					case "oversize":
						w.Write(bytes.Repeat([]byte(" "), 16385))
						return
					case "lost":
						panic(http.ErrAbortHandler)
					}
				case 5:
					switch tc.name {
					case "both-absent":
						delete(f, "path")
					case "moved":
						f["path"], _ = json.Marshal(g.folder + "/catalog-neighbor/original")
					case "same-bytes-new-path":
						f["path"], _ = json.Marshal(g.folder + "/other/original")
					case "wrong-name":
						f["name"] = []byte("\"sensitive-token\"")
					}
				}
				data, _ = json.Marshal(f)
				if tc.name == "cumulative" && (idx == 3 || idx == 6) {
					data = append(data, bytes.Repeat([]byte(" "), catalog.Limit-len(data))...)
				}
				w.Write(data)
			}))
			defer srv.Close()
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			o := readMetadata(ctx, g, wire{srv})
			if o.result != tc.result || o.calls != tc.n || int(sent.Load()) != tc.n || o.bytes > 2*catalog.Limit+1 {
				t.Fatalf("got %s calls=%d", o.result, o.calls)
			}
			want := [2]string{"none", "none"}
			switch tc.name {
			case "mixed":
				want = [2]string{"target", "server"}
			case "both-absent":
				want = [2]string{"target", "target"}
			case "both-present":
				want = [2]string{"server", "server"}
			}
			if o.paths != want {
				t.Fatal("evidence promotion")
			}
			var report bytes.Buffer
			o.print(&report)
			for _, private := range []string{"fixture", "synthetic", g.folder, "private-hash", "sensitive-token", "Koofr", "Basic"} {
				if strings.Contains(report.String(), private) {
					t.Fatal("leak")
				}
			}
		})
	}
}
