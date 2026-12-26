//go:build writelab

package reservation

import (
	"context"
	"crypto/md5"
	"crypto/sha256"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"example.org/koofrcontract/internal/writeprobe"
)

func testMarkers(t *testing.T, a Initial, tree [3]creation) {
	for _, fault := range []string{"", "lost", "redirect", "stale accepted", "changed", "trash", "pending", "prior", "bad response", "review", "review-changed"} {
		t.Run("marker-"+fault, func(t *testing.T) {
			local := a
			local.Directory = t.TempDir()
			if err := os.CopyFS(local.Directory, os.DirFS(a.Directory)); err != nil {
				t.Fatal(err)
			}
			calls := 0
			observe := func(_ context.Context, _ writeprobe.Config, _ [32]byte, _ string, state int) (writeprobe.Evidence, writeprobe.Deletion, error) {
				e := a.Empty
				e.At = time.Now().Unix()
				e.Tree = hash(tree[:])
				d := writeprobe.Deletion{State: state, Current: 1}
				if state == 1 {
					d.Stamp = 2
				}
				if state == 2 && fault != "trash" {
					d.Trash = hash("receipt")
				}
				if calls == 2 && (fault == "changed" || fault == "review-changed") {
					d.Stamp = 3
				}
				if calls == 0 && fault == "prior" {
					e.Tree = hash("bad")
				}
				return e, d, nil
			}
			tr := checkTransport(func(r *http.Request) (*http.Response, error) {
				calls++
				q := r.URL.Query()
				code, data := 200, ""
				if calls == 1 {
					if r.Method != "POST" || q.Get("filename") != "marker" || q.Get("autorename") != "false" || len(q) != 4 || q.Get("path") != a.Candidate.Root+"/check" {
						t.Fatal("marker route")
					}
					data = fmt.Sprintf(`{"name":"marker","size":9,"hash":"%x"}`, md5.Sum([]byte("discard-1")))
				} else {
					v := "discard-1"
					if calls == 2 {
						v = "stale"
						code = 409
						if strings.HasPrefix(fault, "review") {
							code = 400
						}
					}
					if r.Method != "DELETE" || r.URL.Host != "app.koofr.net" || r.URL.Path != "/api/v2/mounts/"+a.Empty.Mount+"/files/remove" ||
						len(q) != 4 || q.Get("path") != a.Candidate.Root+"/check/marker" || q.Get("removeIfHash") != fmt.Sprintf("%x", md5.Sum([]byte(v))) ||
						q.Get("removeIfModified") != "2" || q.Get("removeIfSize") != "9" || r.Body != nil {
						t.Fatal("conditional scope")
					}
					switch fault {
					case "lost":
						return nil, io.ErrUnexpectedEOF
					case "redirect":
						code = 302
					case "stale accepted":
						code = 200
					case "bad response":
						data = "bad"
					}
				}
				return &http.Response{StatusCode: code, ContentLength: int64(len(data)), Body: io.NopCloser(strings.NewReader(data))}, nil
			})
			if fault == "pending" {
				if os.WriteFile(filepath.Join(local.Directory, "witness", "00015.json"), []byte("{}"), 0600) != nil {
					t.Fatal("witness")
				}
			}
			run := func() (Receipt, error) { return local.marker(context.Background(), hash("trial"), observe, tr) }
			out, e := run()
			if (e == nil) != (fault == "") || fault == "" && (out.Verified != 3 || out.Reserved != 3 || out.Payload != 9) {
				t.Fatal("outcome")
			}
			expected := map[string]int{"": 3, "lost": 2, "redirect": 2, "stale accepted": 2, "changed": 2, "trash": 3, "bad response": 3, "review": 2, "review-changed": 2}
			if calls != expected[fault] {
				t.Fatal("unexpected send")
			}
			if _, e = run(); e == nil || calls != expected[fault] {
				t.Fatal("replayed")
			}
			if fault == "trash" {
				raw, err := os.ReadFile(filepath.Join(local.Directory, "journal", "00019.json"))
				if err != nil {
					t.Fatal("review")
				}
				tip := sha256.Sum256(raw)
				if local.observeRemoval(context.Background(), tip, hash("wrong"), observe) == nil ||
					local.observeRemoval(context.Background(), tip, hash("trial"), observe) == nil {
					t.Fatal("false settlement")
				}
				confirmed := func(ctx context.Context, c writeprobe.Config, account [32]byte, mount string, state int) (writeprobe.Evidence, writeprobe.Deletion, error) {
					e, d, err := observe(ctx, c, account, mount, state)
					d.Trash = hash("observed")
					return e, d, err
				}
				if local.observeRemoval(context.Background(), tip, hash("trial"), confirmed) != nil ||
					local.observeRemoval(context.Background(), tip, hash("trial"), confirmed) == nil || calls != 3 {
					t.Fatal("observation replay")
				}
			}
			if strings.HasPrefix(fault, "review") {
				raw, err := os.ReadFile(filepath.Join(local.Directory, "journal", "00017.json"))
				if err != nil {
					t.Fatal("review")
				}
				r := Refusal{sha256.Sum256(raw), hash("trial"), 400}
				verify := func(ref Refusal) error {
					_, e := local.markerTrial(context.Background(), hash("review"), observe, tr, &ref)
					return e
				}
				if verify(Refusal{r.Head, hash("wrong"), 400}) == nil || verify(Refusal{r.Head, r.Image, 409}) == nil || calls != 2 {
					t.Fatal("unbound")
				}
				if fault == "review-changed" {
					if verify(r) == nil || calls != 2 {
						t.Fatal("changed")
					}
				} else if verify(r) != nil || calls != 3 || verify(r) == nil || calls != 3 {
					t.Fatal("review replay")
				}
			}
		})
	}
}
