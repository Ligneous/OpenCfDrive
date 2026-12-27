//go:build writelab

package writeprobe

import (
	"context"
	"fmt"
	"io"
	"net/http"
	"strings"
	"testing"
)

type libraryTransport func(*http.Request) (*http.Response, error)

func TestBodyMeterAndSnapshot(t *testing.T) {
	var last int
	r := &trafficReader{r: strings.NewReader("headPAYLOADtail"), send: true, offset: 4, limit: 7, report: func(sent bool, n int) {
		if !sent || n <= last || n > 7 {
			t.Fatal("counted envelope or duplicate")
		}
		last = n
	}}
	for buf := make([]byte, 3); ; {
		_, err := r.Read(buf)
		if err == io.EOF {
			break
		}
		if err != nil {
			t.Fatal(err)
		}
	}
	if last != 7 {
		t.Fatal("short")
	}
	data := []byte{0, 255, 132}
	q := LibraryRequest{ID: strings.Repeat("e", 32), Kind: "create", Path: "test/a/item", SHA256: Hash(data), Data: data}
	catalog := Catalog{"test": {Dir: true}, "test/a": {Dir: true}}
	if !q.Validate(catalog, true) {
		t.Fatal("nested upload")
	}
	q.Data[0]++
	if q.Validate(catalog, true) {
		t.Fatal("changed snapshot")
	}
	q.Data[0]--
	catalog["test/a/item"] = q.Target()
	if q.Validate(catalog, true) {
		t.Fatal("create collision")
	}
}

func (f libraryTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestLibraryPathsAndConditions(t *testing.T) {
	data := []byte{0, 129, 75}
	row := Member{Path: "folder/bytes.bin", Size: 42, Modified: 1700000000000, MD5: strings.Repeat("a", 32), SHA256: strings.Repeat("b", 64)}
	catalog := Catalog{row.Path: row, "folder": {Path: "folder", Dir: true}}
	r := LibraryRequest{"replace", strings.Repeat("d", 32), row.Path, &row, data, Hash(data)}
	if !r.Validate(catalog, true) {
		t.Fatal("blocked")
	}
	for _, name := range []string{"folder/../bytes.bin", "folder/BYTES.BIN", "FOLDER/bytes.bin", "outside/bytes.bin", "/absolute", "folder/CON", "folder/b%252F"} {
		other := r
		other.Path = name
		if other.Validate(catalog, true) {
			t.Fatal("path")
		}
	}
	called := 0
	c := Config{Reserve: func(int64) error { return nil }, Record: func(int64) error { return nil }}
	w := Workspace{base: "/api/v2/mounts/local/files/", rootPath: "/test/library23", p: probe{Config: c, origin: "https://app.koofr.net", transport: libraryTransport(func(q *http.Request) (*http.Response, error) {
		called++
		p := q.URL.Query()
		if q.Method != "POST" || q.URL.Host != "app.koofr.net" || q.URL.Path != "/content/api/v2/mounts/local/files/put" || p.Get("path") != "/test/library23/folder" || p.Get("autorename") != "false" || p.Get("overwriteIfHash") != row.MD5 || p.Get("overwriteIfSize") != "42" || p.Get("overwriteIfModified") != "1700000000000" || q.GetBody != nil {
			t.Fatal("route")
		}
		return &http.Response{StatusCode: 409, Body: io.NopCloser(strings.NewReader(""))}, nil
	})}}
	ok, e := w.Send(context.Background(), r)
	if ok || e != nil || called != 1 {
		t.Fatal("unexpected retry")
	}
	for _, body := range []string{`{"files":[]}`, `{"files":[{"name":"folder","type":"dir"},{"name":"folder","type":"dir"}]}`, `{"files":[{"name":"other","type":"dir"}]}`, `{"files":[],"next":"more"}`} {
		w.p.transport = libraryTransport(func(q *http.Request) (*http.Response, error) {
			return &http.Response{StatusCode: 200, Header: http.Header{"Content-Type": {"application/json"}}, ContentLength: int64(len(body)), Body: io.NopCloser(strings.NewReader(body))}, nil
		})
		if _, e := w.List(context.Background(), catalog); e == nil {
			t.Fatal(fmt.Errorf("unexpected catalog"))
		}
	}
}
