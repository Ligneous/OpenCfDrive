package main

import (
	"bytes"
	"encoding/json"
	"net/http"
	"net/url"
	"strings"
	"unicode/utf8"
)

// Each SDK request must have one unambiguous representation. Rebuild the
// outbound GET from the independent expected target, never from SDK input.
type reader struct {
	host, auth string
	targets    []string
	next       http.RoundTripper
}

func newReader(s scope, base, auth string, next http.RoundTripper) *reader {
	mount := "/api/v2/mounts/" + s.mount
	return &reader{base, auth, []string{"/api/v2/user", mount, mount + "/files/list?path=" + url.QueryEscape(s.folder+"/catalog")}, next}
}

func (r *reader) RoundTrip(req *http.Request) (*http.Response, error) {
	if len(r.targets) == 0 {
		return nil, stopped
	}
	expected := r.targets[0]
	remaining := r.targets[1:]
	r.targets = nil
	p, q, _ := strings.Cut(expected, "?")
	u := req.URL
	if req.Method != "GET" || req.Host != u.Host || u.Scheme != "https" || "https://"+u.Host != r.host ||
		u.User != nil || u.Path != "" || u.RawPath != "" || u.Opaque != p || u.RawQuery != q || u.RequestURI() != expected ||
		u.ForceQuery || u.Fragment != "" || u.RawFragment != "" || u.OmitHost || req.RequestURI != "" ||
		req.Body != nil || req.ContentLength != 0 || len(req.TransferEncoding) != 0 || len(req.Trailer) != 0 ||
		len(req.Header) != 3 || req.Header.Get("Authorization") != r.auth || r.auth == "" ||
		req.Header.Get("Accept") != "application/json" || req.Header.Get("User-Agent") != "go koofrclient" {
		return nil, stopped
	}
	for _, v := range req.Header {
		if len(v) != 1 {
			return nil, stopped
		}
	}
	safe, err := http.NewRequestWithContext(req.Context(), "GET", r.host+expected, nil)
	if err != nil || safe.URL.RequestURI() != expected {
		return nil, stopped
	}
	safe.Header.Set("Authorization", r.auth)
	safe.Header.Set("Accept", "application/json")
	safe.Header.Set("User-Agent", "go koofrclient")
	response, err := r.next.RoundTrip(safe)
	if err != nil {
		return nil, stopped
	}
	if response.StatusCode == 200 {
		r.targets = remaining
	}
	return response, nil
}

// Reject duplicate fields before the SDK can silently merge values.
func uniqueJSON(b []byte) bool {
	if !utf8.Valid(b) || !json.Valid(b) {
		return false
	}
	d := json.NewDecoder(bytes.NewReader(b))
	d.UseNumber()
	var visit func(int) bool
	visit = func(depth int) bool {
		if depth > 32 {
			return false
		}
		v, e := d.Token()
		if e != nil {
			return false
		}
		if v != json.Delim('{') && v != json.Delim('[') {
			return true
		}
		seen := map[string]bool{}
		for d.More() {
			if v == json.Delim('{') {
				key, e := d.Token()
				name, ok := key.(string)
				name = strings.ToUpper(name)
				if e != nil || !ok || seen[name] {
					return false
				}
				seen[name] = true
			}
			if !visit(depth + 1) {
				return false
			}
		}
		_, e = d.Token()
		return e == nil
	}
	return visit(0)
}
