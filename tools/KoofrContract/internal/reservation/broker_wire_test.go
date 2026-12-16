package reservation

import (
	"bytes"
	"crypto/md5"
	"crypto/sha256"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"path"
	"sync/atomic"
	"testing"
	"time"

	sdk "github.com/koofr/go-koofrclient"
)

// Only a test binary links a sender. Each conditional call is bound to its
// own synthetic TLS server with a trusted fixture certificate and no proxy.
func TestBrokerWire(t *testing.T) {
	for _, op := range []string{"replace", "delete", "rmdir"} {
		for _, fault := range []string{"success", "denied", "changed", "lost", "redirect", "renamed"} {
			t.Run(op+"/"+fault, func(t *testing.T) {
				req, a, _ := setup(t)
				p := &req.Permit
				p.Operation = op
				if op != "replace" {
					req.Body = nil
					p.Body = sha256.Sum256(nil)
					p.Bytes = 0
				}
				if op == "rmdir" {
					p.Source = p.Scope.Root + "/check/folder"
					p.Target = p.Source
					p.Old.Bytes = 0
					p.Old.MD5 = ""
					req.Observation.Old = p.Old
				}
				before := snapshot{hash([]string{"original:old", "folder/"}), hash("initial versions"), hash("initial trash")}
				after := before
				switch op {
				case "replace":
					after.Members = hash([]string{"original:new", "folder/"})
					after.Versions = hash("versions with old")
				case "delete":
					after.Members = hash([]string{"folder/"})
					after.Trash = hash("trash with old")
				case "rmdir":
					after.Members = hash([]string{"original:old"})
					after.Trash = hash("trash with empty directory")
				}
				p.Before, p.After = before, after
				req.Observation.Observed = before
				a.sign(&req)
				var calls atomic.Int32
				result := make(chan snapshot, 1)
				srv := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
					if calls.Add(1) != 1 {
						t.Error("unexpected retry")
						w.WriteHeader(400)
						return
					}
					method, route := "DELETE", "/api/v2/mounts/test/files/remove"
					query := url.Values{"path": {p.Target}}
					switch op {
					case "delete":
						query.Set("removeIfHash", fmt.Sprintf("%x", md5.Sum([]byte("old"))))
						query.Set("removeIfSize", "3")
						query.Set("removeIfModified", "1700000000123")
					case "rmdir":
						query.Set("removeIfEmpty", "")
					case "replace":
						method, route = "POST", "/content/api/v2/mounts/test/files/put"
						query = url.Values{"path": {p.Scope.Root + "/check"}, "filename": {"original"}, "info": {"true"}, "autorename": {"false"},
							"overwriteIfHash": {fmt.Sprintf("%x", md5.Sum([]byte("old")))}, "overwriteIfSize": {"3"}, "overwriteIfModified": {"1700000000123"}}
						if !multipartMatch(r) {
							t.Error("invalid upload form")
						}
					}
					if r.Header.Get("Authorization") != "" || r.Method != method || r.RequestURI != route+"?"+query.Encode() || method == "DELETE" && r.ContentLength != 0 {
						t.Error("unexpected wire operation")
					}
					w.Header().Set("Content-Type", "application/json")
					switch fault {
					case "redirect":
						result <- before
						http.Redirect(w, r, "/other", 302)
						return
					case "denied":
						result <- before
						w.WriteHeader(412)
						return
					case "changed":
						raced := before
						raced.Members = hash("concurrent content or new child")
						result <- raced
						w.WriteHeader(409)
						return
					case "lost":
						result <- after
						panic(http.ErrAbortHandler)
					case "renamed":
						unexpected := after
						unexpected.Members = hash("extra sibling")
						result <- unexpected
						fmt.Fprint(w, `{"name":"other"}`)
						return
					}
					result <- after
					fmt.Fprint(w, `{"name":"original"}`)
				}))
				defer srv.Close()
				send := func(g permit, body []byte) error {
					api := sdk.NewKoofrClient(srv.URL, false)
					api.Client = srv.Client()
					api.Client.Timeout = 5 * time.Second
					api.Client.CheckRedirect = func(*http.Request, []*http.Request) error { return denied }
					v := g.Old
					switch g.Operation {
					case "delete":
						return api.FilesDeleteWithOptions(g.Scope.Mount, g.Source, &sdk.DeleteOptions{RemoveIfHash: &v.MD5, RemoveIfSize: &v.Bytes, RemoveIfModified: &v.Modified})
					case "rmdir":
						return api.FilesDeleteWithOptions(g.Scope.Mount, g.Source, &sdk.DeleteOptions{RemoveIfEmpty: true})
					case "replace":
						info, err := api.FilesPutWithOptions(g.Scope.Mount, path.Dir(g.Target), path.Base(g.Target), bytes.NewReader(body), &sdk.PutOptions{
							NoRename: true, OverwriteIfHash: &v.MD5, OverwriteIfSize: &v.Bytes, OverwriteIfModified: &v.Modified})
						if err != nil || info == nil || info.Name != path.Base(g.Target) {
							return denied
						}
						return nil
					}
					return denied
				}
				err := req.dispatch(send)
				if calls.Load() != 1 || req.dispatch(send) == nil || calls.Load() != 1 {
					t.Fatal("retry or incomplete dispatch")
				}
				if (err == nil) != (fault == "success" || fault == "renamed" && op != "replace") {
					t.Fatal("unexpected receipt")
				}
				state := "applied"
				if fault == "denied" || fault == "changed" || fault == "redirect" {
					state = "refused"
				}
				obs := req.final(t, state)
				select {
				case obs.Observed = <-result:
				default:
					t.Fatal("no independent observation")
				}
				if fault == "lost" {
					obs.Final = false
					if req.settle(a, obs) == nil {
						t.Fatal("missing finality")
					}
					obs.Final = true // The fixture now attests terminal execution separately.
				}
				ok := req.settle(a, obs) == nil
				if ok != (fault != "changed" && fault != "renamed") || req.dispatch(send) == nil || calls.Load() != 1 {
					t.Fatal("unsafe disposition")
				}
				tip, _, err := req.Gate.head(Digest{})
				if err != nil || ok != (tip.Pending == (Plan{})) || tip.Total.Uploaded != p.Bytes || tip.Total.Displaced != p.Old.Bytes {
					t.Fatal("invalid journal")
				}
			})
		}
	}
}

func multipartMatch(r *http.Request) bool {
	m, e := r.MultipartReader()
	if e != nil {
		return false
	}
	f, e := m.NextPart()
	if e != nil || f.FormName() != "file" || f.FileName() != "dummy" {
		return false
	}
	data, e := io.ReadAll(io.LimitReader(f, 4))
	if e != nil || string(data) != "new" {
		return false
	}
	_, e = m.NextPart()
	return e == io.EOF
}
