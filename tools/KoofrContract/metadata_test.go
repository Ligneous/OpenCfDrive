package koofrcontract

import (
	"bytes"
	"errors"
	"io"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"

	sdk "github.com/koofr/go-koofrclient"
)

type observation struct {
	Method, Class string
	Status, Bytes int
}

// This test-only transport accepts exactly three synthetic metadata routes.
// No URL override, secrets, redirection, proxy or request body.
type metadataOnly struct {
	next   http.RoundTripper
	origin string
	audit  []observation
}

var denied = errors.New("outside the metadata contract")

func (m *metadataOnly) RoundTrip(req *http.Request) (*http.Response, error) {
	u := req.URL
	// The pinned SDK places the escaped path in Opaque. Match the exact wire target below.
	if req.Method != "GET" || req.Body != nil || req.ContentLength != 0 || req.Header.Get("Range") != "" ||
		req.Header.Get("Authorization") != "" || u.User != nil || u.Fragment != "" || (u.Opaque != "" && u.Path != "") ||
		req.Host != u.Host || u.Scheme != "https" || "https://"+u.Host != m.origin {
		return nil, denied
	}
	var class string
	switch u.RequestURI() {
	case "/api/v2/user":
		class = "user"
	case "/api/v2/mounts":
		class = "mounts"
	case "/api/v2/mounts/test/files/list?path=%2Ffixture":
		class = "list"
	default:
		return nil, denied
	}
	res, err := m.next.RoundTrip(req)
	if err != nil {
		m.audit = append(m.audit, observation{req.Method, class, 0, 0})
		return nil, err
	}
	defer res.Body.Close()
	const limit = 1 << 20
	payload, err := io.ReadAll(io.LimitReader(res.Body, limit+1))
	m.audit = append(m.audit, observation{req.Method, class, res.StatusCode, len(payload)})
	if err != nil || len(payload) > limit || res.StatusCode != 200 ||
		res.Header.Get("Content-Type") != "application/json" || res.Header.Get("Content-Range") != "" {
		return nil, denied
	}
	res.Body = io.NopCloser(bytes.NewReader(payload))
	return res, nil
}

func TestMetadataOnly(t *testing.T) {
	for _, mode := range []string{"match", "redirect", "wrong-owner", "changed", "omission", "missing-hash", "partial"} {
		t.Run(mode, func(t *testing.T) {
			srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				w.Header().Set("Content-Type", "application/json")
				switch r.RequestURI {
				case "/api/v2/user":
					io.WriteString(w, `{"id":"fixture"}`)
				case "/api/v2/mounts":
					if mode == "wrong-owner" {
						io.WriteString(w, `{"mounts":[{"id":"test","type":"device","online":true,"permissions":{"READ":true},"owner":{"id":"other"}}]}`)
						return
					}
					io.WriteString(w, `{"mounts":[{"id":"test","type":"device","online":true,"permissions":{"READ":true},"owner":{"id":"fixture"}}]}`)
				case "/api/v2/mounts/test/files/list?path=%2Ffixture":
					switch mode {
					case "redirect":
						http.Redirect(w, r, "/content", 302)
					case "partial":
						io.WriteString(w, `{"files":[`)
					case "omission":
						io.WriteString(w, `{"files":[]}`)
					case "missing-hash":
						io.WriteString(w, `{"files":[{"name":"abc","type":"file","size":3}]}`)
					case "changed":
						io.WriteString(w, `{"files":[{"name":"abc","type":"file","size":3,"hash":"d16fb36f0911f878998c136191af705e"}]}`)
					default:
						io.WriteString(w, `{"files":[{"name":"abc","type":"file","size":3,"hash":"900150983cd24fb0d6963f7d28e17f72"}]}`)
					}
				default:
					t.Error("unapproved route reached the server")
				}
			}))
			defer srv.Close()
			client := srv.Client()
			client.Timeout = 5 * time.Second
			client.CheckRedirect = func(*http.Request, []*http.Request) error { return denied }
			gate := &metadataOnly{next: client.Transport, origin: srv.URL}
			client.Transport = gate
			c := sdk.NewKoofrClient(srv.URL, false)
			c.Client = client
			for _, probe := range []struct{ method, route string }{
				{"GET", "/content"}, {"GET", "/api/v2/mounts/test/files/list?path=%2Fother"},
				{"DELETE", "/api/v2/user"}, {"GET", "/api/v2/user"},
			} {
				req, _ := http.NewRequest(probe.method, srv.URL+probe.route, nil)
				if probe.route == "/api/v2/user" && probe.method == "GET" {
					req.Header.Set("Range", "bytes=0-1")
				}
				if _, err := client.Do(req); !errors.Is(err, denied) {
					t.Fatal("expected rejection")
				}
			}
			user, err := c.UserInfo()
			if err != nil || user.Id != "fixture" {
				t.Fatal("user mismatch")
			}
			mounts, err := c.Mounts()
			if err != nil || len(mounts) != 1 {
				t.Fatal("mount mismatch")
			}
			m := mounts[0]
			if m.Id != "test" || !m.Online || !m.Permissions.Read || m.Type != "device" || m.Owner.Id != user.Id {
				if mode != "wrong-owner" || len(gate.audit) != 2 {
					t.Fatal("unexpected scope")
				}
				return
			}
			rows, err := c.FilesList(m.Id, "/fixture")
			if len(gate.audit) != 3 || gate.audit[2].Class != "list" {
				t.Fatal("request count")
			}
			if (err != nil) != (mode == "redirect" || mode == "partial") {
				t.Fatal("unexpected response handling")
			}
			match := err == nil && len(rows) == 1 && rows[0].Name == "abc" && rows[0].Type == "file" &&
				rows[0].Size == 3 && rows[0].Hash == "900150983cd24fb0d6963f7d28e17f72"
			if match != (mode == "match") {
				t.Fatal("incorrect evidence")
			}
			t.Logf("metadata requests %+v", gate.audit)
		})
	}
}
