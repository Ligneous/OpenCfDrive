package koofrcontract

import (
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"strings"
	"sync/atomic"
	"testing"

	sdk "github.com/koofr/go-koofrclient"
)

// Exercise the pinned SDK, including its HTTP error mapping. The server
// deliberately makes no assumptions about predicate precedence or atomicity.
func TestConditionalRequests(t *testing.T) {
	hash := "d41d8cd98f00b204e9800998ecf8427e"
	size, modified := int64(0), int64(1700000000123)
	for _, op := range []string{"directory", "delete", "replace", "flags", "rclone", "ordinary"} {
		for _, status := range []int{200, 403, 404, 409, 412, 503, 0} {
			t.Run(fmt.Sprintf("%s/%d", op, status), func(t *testing.T) {
				var count atomic.Int32
				var del sdk.DeleteOptions
				var put sdk.PutOptions
				method, path := "DELETE", "/api/v2/mounts/test/files/remove"
				query := url.Values{"path": {"/sample +"}}
				switch op {
				case "directory":
					del.RemoveIfEmpty = true
					query.Set("removeIfEmpty", "")
				case "delete":
					del.RemoveIfHash, del.RemoveIfSize, del.RemoveIfModified = &hash, &size, &modified
					query.Set("removeIfHash", hash)
					query.Set("removeIfSize", "0")
					query.Set("removeIfModified", "1700000000123")
				case "replace", "flags", "rclone":
					method, path = "POST", "/content/api/v2/mounts/test/files/put"
					query = url.Values{"path": {"/"}, "filename": {"sample +"}, "info": {"true"}}
					if op != "rclone" {
						put.OverwriteIfHash, put.OverwriteIfSize, put.OverwriteIfModified = &hash, &size, &modified
						query.Set("overwriteIfHash", hash)
						query.Set("overwriteIfSize", "0")
						query.Set("overwriteIfModified", "1700000000123")
					}
					if op != "replace" {
						put.NoRename, put.ForceOverwrite, put.OverwriteIgnoreNonExisting = true, true, true
						query.Set("autorename", "false")
						query.Set("overwrite", "true")
						query.Set("overwriteIgnoreNonexisting", "")
					}
				}

				server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
					count.Add(1)
					if r.Method != method || r.URL.Path != path || r.URL.Query().Encode() != query.Encode() || r.Header.Get("Authorization") != "" {
						t.Error("unexpected request")
					}
					if method == "POST" {
						file, _, err := r.FormFile("file")
						if err != nil {
							t.Error(err)
							w.WriteHeader(400)
							return
						}
						defer file.Close()
						data, err := io.ReadAll(file)
						if err != nil || string(data) != "synthetic" {
							t.Error("unexpected upload")
						}
					}
					if status == 0 {
						panic(http.ErrAbortHandler)
					}
					w.Header().Set("Content-Type", "application/json")
					w.WriteHeader(status)
					if status == 200 {
						fmt.Fprint(w, `{"name":"other"}`)
					} else {
						fmt.Fprint(w, `{"error":"synthetic"}`)
					}
				}))
				defer server.Close()
				c := sdk.NewKoofrClient(server.URL, false)
				var err error
				conflict := sdk.ErrCannotRemove
				if method == "POST" {
					var info *sdk.FileInfo
					info, err = c.FilesPutWithOptions("test", "/", "sample +", strings.NewReader("synthetic"), &put)
					conflict = sdk.ErrCannotOverwrite
					if status == 200 && (info == nil || info.Name != "other") {
						t.Error("expected returned name to be observable")
					}
				} else if op == "ordinary" {
					err = c.FilesDelete("test", "/sample +")
				} else {
					err = c.FilesDeleteWithOptions("test", "/sample +", &del)
				}
				if count.Load() != 1 {
					t.Fatal("expected exactly one request")
				}
				if (status == 200) != (err == nil) || (status == 409) != errors.Is(err, conflict) {
					t.Fatalf("unexpected SDK result %v", err)
				}
			})
		}
	}
}
