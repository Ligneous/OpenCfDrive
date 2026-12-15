//go:build !phasea

package main

import (
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
)

func TestRehearsal(t *testing.T) {
	for _, action := range []string{"read", "delete", "replace", "deny-delete", "deny-replace", "nonempty", "empty"} {
		t.Run(action, func(t *testing.T) {
			s := scope{action, "test", "mount", "device", "/ocfd-lab-" + strings.Repeat("a", 32)}
			var writes, reads atomic.Int32
			server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				w.Header().Set("Content-Type", "application/json")
				if r.Method != "GET" {
					writes.Add(1)
					if action == "read" {
						t.Error("read attempted mutation")
					}
					if strings.HasPrefix(action, "deny") || action == "nonempty" {
						w.WriteHeader(409)
						return
					}
					if action == "replace" {
						fmt.Fprintf(w, `{"name":"original","hash":"%s"}`, digest("fixture-b"))
					} else {
						fmt.Fprint(w, "{}")
					}
					return
				}
				reads.Add(1)
				switch r.URL.Path {
				case "/api/v2/user":
					fmt.Fprint(w, `{"id":"test","email":"sample.invalid"}`)
				case "/api/v2/mounts/mount":
					fmt.Fprint(w, `{"isShared":false,"id":"mount","type":"device","isPrimary":true,"online":true,"permissions":{"READ":true,"write":true},"owner":{"id":"test"}}`)
				case "/api/v2/mounts/mount/files/list":
					files := []any{}
					add := func(k, p string) {
						files = append(files, map[string]any{"name": k, "size": len(p), "type": "file", "hash": digest(p)})
					}
					switch r.URL.Query().Get("path") {
					case s.folder + "/catalog":
						add("empty", "")
						add("original", "fixture-a")
						for i := 0; i < 1001; i++ {
							k := fmt.Sprintf("entry-%06d", i)
							add(k, k)
						}
					case s.folder + "/check":
						if action == "empty" || action == "nonempty" {
							files = append(files, map[string]string{"name": "folder", "type": "dir"})
						} else {
							add("original", "fixture-a")
						}
					case s.folder + "/check/folder":
						if action == "nonempty" {
							add("original", "fixture-a")
						}
					default:
						t.Error("scope")
					}
					json.NewEncoder(w).Encode(map[string]any{"files": files})
				default:
					t.Error("route")
				}
			}))
			defer server.Close()
			var log bytes.Buffer
			err := inspect(s, server.URL, server.Client().Transport, "sample.invalid", "not-a-secret", &log)
			denied := strings.HasPrefix(action, "deny") || action == "nonempty"
			if (err != nil) != denied || reads.Load() < 3 || writes.Load() > 1 || (writes.Load() == 0) != (action == "read") {
				t.Fatalf("unexpected disposition %s", log.String())
			}
			for _, private := range []string{"sample.invalid", "not-a-secret", "Authorization", s.folder, "entry-"} {
				if strings.Contains(log.String(), private) {
					t.Error("unsafe audit")
				}
			}
		})
	}
}

func TestScopeSeparation(t *testing.T) {
	s := scope{"read", "test", "mount", "device", "/ocfd-lab-" + strings.Repeat("a", 32)}
	seal := s.seal()
	s.action = "replace"
	if seal == s.seal() {
		t.Fatal("cross-action grant")
	}
	s.folder += "/../outside"
	if s.valid() {
		t.Fatal("ambiguous scope")
	}
	if grant != "" {
		t.Fatal("unexpected live grant")
	}
}
