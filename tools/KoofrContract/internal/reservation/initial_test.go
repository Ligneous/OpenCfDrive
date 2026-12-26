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
	"net/url"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

type checkTransport func(*http.Request) (*http.Response, error)

func (f checkTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestDedicatedInitial(t *testing.T) {
	for _, fault := range []string{"", "protected", "swapped", "held", "redirect", "renamed", "lost", "missing", "extra", "body", "changed-recovery"} {
		t.Run("case-"+fault, func(t *testing.T) {
			x, _ := emptyExperiment(t)
			s := x.Gate.Scope
			tree := initialTree(s)
			c := writeprobe.Config{Email: "new@example.invalid", Password: "synthetic", Root: s.Root, ProtectedAccount: sha256.Sum256([]byte("other")), ProtectedMount: "excluded",
				Reserve: func(int64) error {
					if fault == "held" {
						return denied
					}
					return nil
				}, Record: func(int64) error { return nil }}
			if fault == "protected" {
				c.ProtectedAccount = s.Account
			}
			d := writeprobe.Evidence{Account: s.Account, Mount: s.Mount, Tree: hash(tree[:0]), At: time.Now().Unix(), Recovery: hash("empty")}
			a := Initial{Directory: filepath.Join(t.TempDir(), "one"), Build: s.Build, Binding: s.Run, Candidate: c, Empty: d}
			var sent, seen int
			var actual = []creation{}
			observe := func(_ context.Context, _ writeprobe.Config, user [32]byte, mount string, n int) (writeprobe.Evidence, error) {
				seen++
				v := d
				v.At = time.Now().Unix()
				if user != d.Account || mount != d.Mount || n != sent {
					t.Fatal("binding")
				}
				v.Tree = hash(actual)
				if fault == "swapped" {
					v.Mount = "different"
				}
				if fault == "missing" && n > 0 {
					v.Tree = d.Tree
				}
				if fault == "extra" && n == 3 {
					v.Tree = hash(append(actual, creation{true, "unexpected", ""}))
				}
				if fault == "changed-recovery" && n == 1 {
					v.Recovery = hash("changed")
				}
				return v, nil
			}
			tr := checkTransport(func(r *http.Request) (*http.Response, error) {
				base := "/api/v2/mounts/" + s.Mount + "/files/"
				if r.Method != "POST" || r.URL.Host != "app.koofr.net" || r.URL.Scheme != "https" || r.GetBody != nil || sent >= 3 {
					t.Fatal("transport")
				}
				target := tree[sent].Target
				dir, name := target[:strings.LastIndex(target, "/")], target[strings.LastIndex(target, "/")+1:]
				if dir == "" {
					dir = "/"
				}
				response := ""
				if sent < 2 {
					b, _ := io.ReadAll(r.Body)
					if r.URL.RequestURI() != base+"folder?path="+url.QueryEscape(dir) || string(b) != fmt.Sprintf(`{"name":%q}`, name) {
						t.Fatal("folder")
					}
					actual = append(actual, creation{true, target, ""})
				} else {
					if r.URL.RequestURI() != "/content"+base+"put?autorename=false&filename=original&info=true&path="+url.QueryEscape(dir) {
						t.Fatal("upload")
					}
					reader, e := r.MultipartReader()
					if e != nil {
						t.Fatal(e)
					}
					part, e := reader.NextPart()
					if e != nil || part.FileName() != name || part.FormName() != "file" {
						t.Fatal("part")
					}
					b, _ := io.ReadAll(part)
					if string(b) != "fixture-a" {
						t.Fatal("incorrect bytes")
					}
					actual = append(actual, creation{false, target, string(b)})
					response = fmt.Sprintf(`{"name":"original","size":9,"hash":"%x"}`, md5.Sum(b))
					if fault == "renamed" {
						response = strings.Replace(response, "original", "another", 1)
					}
					if fault == "body" {
						response = "{}"
					}
				}
				sent++
				if fault == "lost" {
					return nil, io.ErrUnexpectedEOF
				}
				status := 200
				if fault == "redirect" {
					status = 302
				}
				return &http.Response{StatusCode: status, ContentLength: int64(len(response)), Body: io.NopCloser(strings.NewReader(response))}, nil
			})
			receipt, err := a.run(context.Background(), observe, tr)
			if fault == "" {
				if err != nil || sent != 3 || seen != 6 || receipt != (Receipt{3, 3, 9}) {
					t.Fatalf("bad final state %+v calls=%d seen=%d", receipt, sent, seen)
				}
			} else if err == nil || receipt.Verified == 3 {
				t.Fatal("unsafe finality")
			}
			if (fault == "held" || fault == "swapped" || fault == "protected") && sent != 0 {
				t.Fatal("escaped")
			}
			if (fault == "lost" || fault == "redirect" || fault == "missing" || fault == "changed-recovery") && sent != 1 {
				t.Fatal("uncertain retry")
			}
			count := sent
			if _, e := a.run(context.Background(), observe, tr); e == nil || sent != count {
				t.Fatal("replay")
			}
		})
	}
}
