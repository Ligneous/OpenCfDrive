//go:build writelab

package writeprobe

import (
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strings"
	"testing"
)

func TestInspectionIsNotAWrite(t *testing.T) {
	items := Catalog{"root": {Path: "root", Dir: true}, "file": {Path: "file"}}
	r := LibraryRequest{Kind: "inspect", Path: "root"}
	if !r.Validate(items, true) || r.Validate(items, false) {
		t.Fatal("binding")
	}
	for _, bad := range []string{"", "file", "root/../file", "Root", "root/", "https://example.invalid"} {
		r.Path = bad
		if r.Validate(items, true) {
			t.Fatal("path")
		}
	}
	r.Path = "root"
	r.Data = []byte("payload")
	if r.Validate(items, true) {
		t.Fatal("body")
	}
}

func TestRetirementReceipt(t *testing.T) {
	m := Member{Path: "folder/new.txt", Size: 7, Modified: 1700000000123, MD5: strings.Repeat("b", 32), SHA256: strings.Repeat("1", 64)}
	for _, code := range []int{204, 409, 412, 400, 302, 500, 0} {
		reserved, charged, calls := 0, 0, 0
		c := Config{Reserve: func(n int64) error { reserved++; return nil }, Record: func(n int64) error { charged++; return nil }}
		w := Workspace{rootPath: "/test/library23", base: "/api/v2/mounts/test/files/", p: probe{Config: c, origin: "https://example.invalid", transport: libraryTransport(func(r *http.Request) (*http.Response, error) {
			calls++
			q := r.URL.Query()
			if reserved != 1 || r.Method != "DELETE" || r.URL.Path != "/api/v2/mounts/test/files/remove" || r.Body != nil || len(q) != 4 ||
				q.Get("path") != "/test/library23/"+m.Path || q.Get("removeIfHash") != m.MD5 || q.Get("removeIfSize") != "7" || q.Get("removeIfModified") != "1700000000123" {
				t.Fatal("scope")
			}
			if code == 0 {
				return nil, io.ErrUnexpectedEOF
			}
			return &http.Response{StatusCode: code, Body: io.NopCloser(strings.NewReader(""))}, nil
		})}}
		bad := m
		bad.Path = "../escape"
		if _, err := w.ConditionalRemove(context.Background(), bad); err == nil || calls != 0 {
			t.Fatal("escape")
		}
		got, e := w.ConditionalRemove(context.Background(), m)
		if got != code {
			t.Fatal("status evidence")
		}
		if calls != 1 || reserved != 1 || (code == 0) != (charged == 0) || (code == 204 || code == 409 || code == 412) != (e == nil) || e == nil && got != code {
			t.Fatal("receipt", code)
		}
	}
}

func TestTruncatedAcknowledgementIsNotAReceipt(t *testing.T) {
	m := Member{Path: "test.txt", Size: 7, Modified: 1700000000123, MD5: strings.Repeat("b", 32), SHA256: strings.Repeat("1", 64)}
	charges := 0
	c := Config{Reserve: func(int64) error { return nil }, Record: func(int64) error { charges++; return nil }}
	w := Workspace{base: "/api/v2/mounts/test/files/", p: probe{Config: c, origin: "https://example.invalid", transport: libraryTransport(func(r *http.Request) (*http.Response, error) {
		return &http.Response{StatusCode: 409, Body: io.NopCloser(strings.NewReader("")), ContentLength: 5}, nil
	})}}
	status, err := w.ConditionalRemove(context.Background(), m)
	if charges != 1 || status != 409 || err == nil || err.Error() != "remove-body" {
		t.Fatal("truncated receipt lost its status or was classified as refusal")
	}
}

func TestTrashHistory(t *testing.T) {
	var rows []object
	parse := func(stamp int64) object {
		var item object
		if json.Unmarshal([]byte(fmt.Sprintf("{\"mountId\":\"local\",\"path\":\"/test/library23/again.txt\",\"name\":\"again.txt\",\"size\":7,\"deleted\":%d}", stamp)), &item) != nil {
			t.Fatal("parse")
		}
		return item
	}
	rows = []object{parse(1700000000), {}, parse(1700000100)}
	m := Member{Path: "again.txt", Size: 7, Modified: 1699999999000}
	first := Retirement{ID: strings.Repeat("1", 32), Before: m, Dispatch: 1700000000}
	second := Retirement{ID: strings.Repeat("2", 32), Before: m, Dispatch: 1700000100}
	history := []Retirement{first, second}
	if marker, ok := retainedMarker(rows, "/test", "local", history); !ok || len(marker) != 0 || history[1].Deleted != 1700000100000 {
		t.Fatal("disambiguate")
	}
	for _, bad := range [][]object{rows[:2], {rows[0], rows[0], {}}, {rows[0], parse(1700000101), {}}, {rows[0], {}, rows[2], {}}} {
		if _, ok := retainedMarker(bad, "/test", "local", history); ok {
			t.Fatal("unsafe tombstone")
		}
	}
	if _, ok := retainedMarker(rows, "/test", "other", history); ok {
		t.Fatal("foreign")
	}
}

func TestHistoricalMarkerRetention(t *testing.T) {
	const emptyPage = `{"files":[],"mounts":{},"pageInfo":{},"retentionDays":7}`
	const deadline = 1700000000 + 7*86400 + 60
	var d object
	if json.Unmarshal([]byte(emptyPage), &d) != nil {
		t.Fatal("page")
	}
	p := probe{Config: Config{libraryRoot: true, scheduled: true, auditSince: 1700000000}}
	if p.afterMarkerRetention(d, "local", deadline) {
		t.Fatal("no terminal anchor")
	}
	p.agedMarker = new(int64)
	if p.afterMarkerRetention(d, "local", deadline-1) || !p.afterMarkerRetention(d, "local", deadline) || *p.agedMarker != 7 {
		t.Fatal("wrong window")
	}
	for _, bad := range []string{
		strings.Replace(emptyPage, "7", "8", 1),
		strings.Replace(emptyPage, "[]", "null", 1),
		strings.Replace(emptyPage, "[]", "[{}]", 1),
		strings.Replace(emptyPage, "{}", `{"other":{}}`, 1),
		strings.Replace(emptyPage, `"pageInfo":{}`, `"pageInfo":{"cursor":"next"}`, 1),
	} {
		var item object
		if json.Unmarshal([]byte(bad), &item) != nil || p.afterMarkerRetention(item, "local", deadline+86400) {
			t.Fatal("unexpected page")
		}
	}
	p.Root = "/test"
	p.Retired = []Retirement{{ID: strings.Repeat("a", 32), Before: Member{Path: "file", Size: 1, Modified: 1}, Dispatch: deadline}}
	if p.afterMarkerRetention(d, "local", deadline+10) {
		t.Fatal("lost new evidence")
	}
	var fresh object
	body := fmt.Sprintf(`{"files":[{"mountId":"local","path":"/test/library23/file","name":"file","size":1,"deleted":%d}],"mounts":{"local":{}},"pageInfo":{},"retentionDays":7}`, deadline+1)
	if json.Unmarshal([]byte(body), &fresh) != nil || !p.afterMarkerRetention(fresh, "local", deadline+10) || p.Retired[0].Deleted == 0 {
		t.Fatal("fresh evidence")
	}
}
