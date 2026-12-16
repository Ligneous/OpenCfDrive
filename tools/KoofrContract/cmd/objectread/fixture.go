package main

import (
	"bytes"
	"encoding/json"
	"example.org/koofrcontract/internal/catalog"
	"io"
	"net/http"
	"strings"
)

// In-memory rehearsal. The online transport never uses these values.
type fixture struct{ index int }

func (f *fixture) RoundTrip(r *http.Request) (*http.Response, error) {
	root := "/ocfd-lab-" + strings.Repeat("a", 32) + "/catalog"
	encoded := "%2F" + strings.TrimSuffix(root[1:], "/catalog") + "%2Fcatalog"
	list := "/api/v2/mounts/native/files/list?path=" + encoded
	info := "/api/v2/mounts/native/files/info?path=" + encoded + "%2F"
	want := []string{"/api/v2/user", "/api/v2/mounts/native", list, info + "empty", info + "original", list}
	i := f.index
	f.index++
	if i >= len(want) || r.Method != "GET" || r.URL.RequestURI() != want[i] || r.Body != nil {
		return nil, catalog.Stop
	}
	var data []byte
	switch i {
	case 0:
		data = []byte(`{"id":"sample","email":"fixture.invalid"}`)
	case 1:
		data = []byte(`{"id":"native","type":"device","origin":"hosted","online":true,"isShared":false,"isPrimary":true,"permissions":{"READ":true},"owner":{"id":"sample"}}`)
	case 2, 5:
		data, _ = json.Marshal(catalog.Sample())
	case 3, 4:
		member := catalog.Sample().Files[i-3]
		data, _ = json.Marshal(struct {
			catalog.Entry
			Path string `json:"path"`
		}{member, root + "/" + member.Name})
	}
	return &http.Response{Body: io.NopCloser(bytes.NewReader(data)), StatusCode: 200, Header: http.Header{"Content-Type": {"application/json"}}, ContentLength: int64(len(data))}, nil
}
