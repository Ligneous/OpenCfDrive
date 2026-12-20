//go:build rangeread

package main

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"strconv"
	"strings"

	"example.org/koofrcontract/internal/catalog"
)

// Independent offline oracle. No endpoint, cookies or credential lookup.
type rangeFixture struct{}

func (f *rangeFixture) RoundTrip(req *http.Request) (*http.Response, error) {
	const prefix = "/api/v2/mounts/native"
	path := "%2Focfd-lab-" + strings.Repeat("a", 32) + "%2Fcatalog"
	target := req.URL.RequestURI()
	if req.Method != "GET" || req.Body != nil {
		return nil, catalog.Stop
	}
	for i, s := range []string{"/api/v2/user", prefix, prefix + "/files/list?path=" + path,
		prefix + "/files/info?path=" + path + "%2Fempty", prefix + "/files/info?path=" + path + "%2Foriginal"} {
		if target == s {
			res, err := (&offlineMetadata{fixture{i}}).RoundTrip(req)
			if err != nil || i != 4 {
				return res, err
			}
			raw, err := io.ReadAll(res.Body)
			res.Body.Close()
			if err != nil {
				return nil, err
			}
			doc := parse(raw)
			delete(doc, "path")
			raw, err = json.Marshal(doc)
			if err != nil {
				return nil, err
			}
			res.ContentLength = int64(len(raw))
			res.Body = io.NopCloser(bytes.NewReader(raw))
			return res, nil
		}
	}
	root := "/content" + prefix + "/files/get?path=" + path + "%2F"
	h := http.Header{}
	value := ""
	status := 200
	switch target {
	case root + "original":
		span := req.Header.Get("Range")
		val, ok := map[string]string{"": "fixture-a", "bytes=1-2": "ix", "bytes=0-1": "fi", "bytes=3-4": "tu", "bytes=7-8": "-a"}[span]
		if !ok {
			return nil, catalog.Stop
		}
		value = val
		if span != "" {
			status = 206
			h.Set("Content-Range", "bytes "+span[6:]+"/9")
		}
	case root + "empty":
		if len(req.Header.Values("Range")) != 0 {
			return nil, catalog.Stop
		}
	default:
		return nil, catalog.Stop
	}
	h.Set("Content-Length", strconv.Itoa(len(value)))
	return &http.Response{StatusCode: status, Header: h, ContentLength: int64(len(value)), Body: io.NopCloser(strings.NewReader(value))}, nil
}
