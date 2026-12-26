//go:build writelab

package reservation

import (
	"context"
	"crypto/md5"
	"crypto/sha256"
	"example.org/koofrcontract/internal/writeprobe"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func TestChallenge(t *testing.T) {
	for _, fault := range []string{"", "receipt", "omission", "stale", "changed", "redirect", "timeout", "duplicate", "after", "witness", "review"} {
		t.Run("probe-"+fault, func(t *testing.T) {
			x, _ := emptyExperiment(t)
			s := x.Gate.Scope
			tree := initialTree(s)
			c := writeprobe.Config{Email: "new@example.invalid", Password: "synthetic", Root: s.Root, ProtectedAccount: sha256.Sum256([]byte("other")), ProtectedMount: "excluded", Reserve: func(int64) error { return nil }, Record: func(int64) error { return nil }}
			d := writeprobe.Evidence{Account: s.Account, Mount: s.Mount, Tree: hash(tree[:0]), At: time.Now().Unix(), Recovery: hash("empty")}
			a := Initial{Directory: filepath.Join(t.TempDir(), "one"), Build: s.Build, Binding: s.Run, Candidate: c, Empty: d}
			observe := func(_ context.Context, _ writeprobe.Config, user [32]byte, mount string, n int) (writeprobe.Evidence, error) {
				v := d
				// Every simulated inventory is a fresh read, as in the live observer.
				v.At = time.Now().Unix()
				v.Tree = hash(tree[:n])
				return v, nil
			}
			response := func(status int, body string) (*http.Response, error) {
				return &http.Response{StatusCode: status, ContentLength: int64(len(body)), Body: io.NopCloser(strings.NewReader(body))}, nil
			}
			object := func(b string) string {
				return fmt.Sprintf(`{"name":"original","size":9,"hash":"%x"}`, md5.Sum([]byte(b)))
			}
			if _, e := a.run(context.Background(), observe, checkTransport(func(r *http.Request) (*http.Response, error) {
				if strings.Contains(r.URL.Path, "/put") {
					return response(200, object("fixture-a"))
				}
				return response(201, "")
			})); e != nil {
				t.Fatal("initial run")
			}
			calls := 0
			state := tree
			see := func(_ context.Context, _ writeprobe.Config, _ [32]byte, _ string, replaced bool) (writeprobe.Evidence, int64, error) {
				v := d
				// Network observation may consume part of the original minute.
				v.At = time.Now().Unix() - 20
				v.Tree = hash(state[:])
				if fault == "omission" {
					v.Tree = d.Tree
				}
				if fault == "changed" && calls == 1 {
					return v, 2, nil
				}
				if fault == "after" && calls == 3 {
					v.Tree = d.Tree
				}
				return v, 1, nil
			}
			tr := checkTransport(func(r *http.Request) (*http.Response, error) {
				calls++
				q := r.URL.Query()
				if r.Method != "POST" || r.URL.Scheme != "https" || r.URL.Host != "app.koofr.net" || r.URL.Path != "/content/api/v2/mounts/"+s.Mount+"/files/put" ||
					q.Get("autorename") != "false" || q.Get("path") != s.Root+"/check" || q.Get("filename") != "original" || q.Has("overwrite") {
					t.Fatal("mutation")
				}
				if calls == 1 && len(q) != 4 || calls > 1 && (len(q) != 7 || q.Get("overwriteIfModified") != "1" || q.Get("overwriteIfSize") != "9" ||
					(q.Get("overwriteIfHash") == fmt.Sprintf("%x", md5.Sum([]byte("fixture-a")))) != (calls == 3)) {
					t.Fatal("condition")
				}
				if fault == "timeout" {
					return nil, io.ErrUnexpectedEOF
				}
				if fault == "redirect" {
					return response(302, "")
				}
				if fault == "review" && calls < 3 {
					return response(400, "")
				}
				if calls < 3 && !(fault == "duplicate" && calls == 1 || fault == "stale" && calls == 2) {
					return response(409, "")
				}
				state[2].Payload = "fixture-b"
				if fault == "receipt" {
					return response(200, "{}")
				}
				return response(200, object("fixture-b"))
			})
			if fault == "witness" {
				a.Binding = hash("new")
			}
			receipt, e := a.challenge(context.Background(), hash("second"), see, tr)
			if fault == "review" {
				if e == nil || calls != 1 {
					t.Fatal("refusal must stop")
				}
				r := Refusal{Image: hash("second"), Status: 400}
				b, err := os.ReadFile(filepath.Join(a.Directory, "journal", "00007.json"))
				if err != nil {
					t.Fatal("pending")
				}
				r.Head = sha256.Sum256(b)
				for _, bad := range []Refusal{{r.Head, r.Image, 200}, {r.Head, hash("other"), 400}, {hash("wrong"), r.Image, 400}} {
					if _, err := a.next(context.Background(), hash("third"), see, tr, &bad); err == nil || calls != 1 {
						t.Fatal("unbound")
					}
				}
				if v, err := a.next(context.Background(), hash("third"), see, tr, &r); err != nil || calls != 3 || v.Verified != 2 {
					t.Fatal("review failed")
				}
				if _, err := a.next(context.Background(), hash("third"), see, tr, &r); err == nil || calls != 3 {
					t.Fatal("replay")
				}
				return
			}
			if fault == "" {
				if e != nil || receipt.Verified != 3 || receipt.Payload != 27 || calls != 3 {
					t.Fatalf("successful sequence stopped %+v", receipt)
				}
				if _, err := a.challenge(context.Background(), hash("second"), see, tr); err == nil || calls != 3 {
					t.Fatal("challenge replay")
				}
				trial := func(body string) error {
					_, err := a.runSteps(context.Background(), hash("scheduled"), see, checkTransport(func(r *http.Request) (*http.Response, error) {
						calls++
						if calls != 4 || r.URL.Query().Get("overwriteIfHash") != fmt.Sprintf("%x", md5.Sum([]byte("fixture-b"))) || r.URL.Query().Get("overwriteIfModified") != "1" {
							t.Fatal("scheduled condition")
						}
						state[2].Payload = "fixture-c"
						return response(200, object("fixture-c"))
					}), nil, func(_ context.Context, nonce Digest) ([]byte, error) {
						if nonce == (Digest{}) {
							t.Fatal("empty challenge")
						}
						return []byte(body), nil
					})
					return err
				}
				if trial("fixture-d") == nil || calls != 3 || trial("fixture-c") != nil || calls != 4 || trial("fixture-c") == nil || calls != 4 {
					t.Fatal("scheduler replay or evidence")
				}
				testMarkers(t, a, state)
				return
			} else if e == nil || receipt.Verified >= 3 {
				t.Fatal("accepted invalid receipt")
			}
			expected := map[string]int{"": 3, "omission": 0, "witness": 0, "changed": 1, "stale": 2, "duplicate": 1, "timeout": 1, "redirect": 1, "receipt": 3, "after": 3}
			if expected[fault] != calls {
				t.Fatal("wrong count", calls)
			}
			if _, e := a.challenge(context.Background(), hash("second"), see, tr); e == nil || calls != expected[fault] {
				t.Fatal("replay")
			}
		})
	}
}
