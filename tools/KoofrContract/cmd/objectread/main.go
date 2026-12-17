// Object-read shares the B-read fixture and strict JSON checks. Only the
// reviewed builds can connect, each with its own fixed metadata scope.
package main

import (
	"bufio"
	"context"
	"crypto/sha256"
	"crypto/tls"
	"encoding/json"
	"fmt"
	"io"
	"mime"
	"net/http"
	"net/url"
	"os"
	"regexp"
	"strings"
	"time"

	"example.org/koofrcontract/internal/catalog"
	"example.org/koofrcontract/internal/strict"
)

const origin = "https://app.koofr.net"

type scope struct{ user, mount, folder string }

func (s scope) valid() bool {
	id := regexp.MustCompile("^[A-Za-z0-9_-]{1,128}$")
	return id.MatchString(s.user) && id.MatchString(s.mount) && regexp.MustCompile("^/ocfd-lab-[a-f0-9]{32}$").MatchString(s.folder)
}
func (s scope) targets() []string {
	mount := "/api/v2/mounts/" + s.mount
	prefix := url.QueryEscape(s.folder + "/catalog")
	list := mount + "/files/list?path=" + prefix
	info := mount + "/files/info?path=" + prefix + "%2F"
	if diagnostic {
		return []string{"/api/v2/user", mount, list, info + "empty"}
	}
	return []string{"/api/v2/user", mount, list, info + "empty", info + "original", list}
}
func (s scope) seal() string {
	domain := "Object-read/v1"
	if diagnostic {
		domain = "Empty-info/v1"
	}
	fields := []string{domain, origin, "device", "hosted", s.user, s.mount, "GET"}
	return fmt.Sprintf("%x", sha256.Sum256([]byte(strings.Join(append(fields, s.targets()...), "\n"))))
}

func fetch(ctx context.Context, t http.RoundTripper, email, pass, label, target string, limit int64, audit io.Writer) ([]byte, error) {
	req, err := http.NewRequestWithContext(ctx, "GET", origin+target, nil)
	if err != nil || req.URL.RequestURI() != target || ctx.Err() != nil || limit <= 0 {
		return nil, catalog.Stop
	}
	req.SetBasicAuth(email, pass)
	req.Header.Set("Accept", "application/json")
	req.Header.Set("User-Agent", "go koofrclient")
	// RoundTrip directly. Never follow a redirect, retry, or consult a proxy.
	res, err := t.RoundTrip(req)
	if err != nil {
		fmt.Fprintf(audit, "GET %s unknown\n", label)
		return nil, catalog.Stop
	}
	defer res.Body.Close()
	media, _, parse := mime.ParseMediaType(res.Header.Get("Content-Type"))
	if res.StatusCode != 200 || len(res.Header.Values("Content-Type")) != 1 || parse != nil || media != "application/json" ||
		len(res.Header.Values("Content-Range")) != 0 || len(res.Header.Values("Content-Encoding")) != 0 ||
		len(res.Header.Values("Link")) != 0 || len(res.Header.Values("Location")) != 0 || res.ContentLength > limit {
		fmt.Fprintf(audit, "GET %s refused status=%d\n", label, res.StatusCode)
		return nil, catalog.Stop
	}
	data, err := io.ReadAll(io.LimitReader(res.Body, limit+1))
	fmt.Fprintf(audit, "GET %s status=200 response_bytes=%d request_bytes=0\n", label, len(data))
	if err != nil || int64(len(data)) > limit || ctx.Err() != nil || len(res.Trailer) > 0 || !strict.UniqueJSON(data) {
		return nil, catalog.Stop
	}
	return data, nil
}

type fields map[string]json.RawMessage

func parse(data []byte) fields {
	var f fields
	if json.Unmarshal(data, &f) != nil {
		return nil
	}
	return f
}
func eq[T comparable](f fields, k string, expected T) bool {
	var v *T
	return json.Unmarshal(f[k], &v) == nil && v != nil && *v == expected
}
func match(f fields, e catalog.Entry) bool {
	return e.Size != nil && eq(f, "name", e.Name) && eq(f, "size", *e.Size) &&
		eq(f, "type", "file") && eq(f, "hash", e.Hash) && eq(f, "modified", e.Modified)
}

func capture(ctx context.Context, s scope, email, pass string, t http.RoundTripper, audit io.Writer) error {
	if !s.valid() || email == "" || pass == "" || strings.ContainsAny(email, ":\r\n") || strings.ContainsAny(pass, "\r\n") {
		return catalog.Stop
	}
	labels := []string{"identity", "mount", "listing-before", "info-empty", "info-original", "listing-after"}
	var first map[string]catalog.Entry
	var empty fields
	parent := s.folder + "/catalog"
	left := int64(2 * catalog.Limit)
	for i, target := range s.targets() {
		max := min(left, int64(16384))
		if i == 2 || i == 5 {
			max = min(left, int64(catalog.Limit))
		}
		b, err := fetch(ctx, t, email, pass, labels[i], target, max, audit)
		if err != nil {
			return catalog.Stop
		}
		left -= int64(len(b))
		f := parse(b)
		switch i {
		case 0:
			if !eq(f, "id", s.user) || !eq(f, "email", email) {
				return catalog.Stop
			}
		case 1:
			if !eq(f, "id", s.mount) || !eq(f, "isPrimary", true) || !eq(f, "isShared", false) || !eq(f, "online", true) ||
				!eq(f, "type", "device") || !eq(f, "origin", "hosted") || !eq(parse(f["owner"]), "id", s.user) || !eq(parse(f["permissions"]), "READ", true) {
				return catalog.Stop
			}
		case 2, 5:
			c, err := catalog.Decode(b, parent)
			var rows []fields
			if err != nil || json.Unmarshal(f["files"], &rows) != nil || len(rows) != catalog.Count {
				return catalog.Stop
			}
			for j, e := range c.Files {
				if diagnostic && e.Name == "empty" {
					empty = rows[j]
				}
				if !match(rows[j], e) || (i == 5 && !match(rows[j], first[e.Name])) {
					return catalog.Stop
				}
			}
			if i == 2 {
				first = c.Index()
			}
		case 3, 4:
			name := []string{"empty", "original"}[i-3]
			if diagnostic {
				explain(audit, f, empty, parent+"/"+name, first[name])
			}
			// Missing independent path is a stop, even when name and MD5 match.
			if !eq(f, "path", parent+"/"+name) || !match(f, first[name]) {
				fmt.Fprintf(audit, "%s object evidence missing or inconsistent\n", labels[i])
				return catalog.Stop
			}
		}
	}
	if ctx.Err() != nil {
		return catalog.Stop
	}
	fmt.Fprintln(audit, summary)
	return nil
}

func transport() *http.Transport {
	return &http.Transport{DisableKeepAlives: true, DisableCompression: true, MaxConnsPerHost: 1,
		TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12}, MaxResponseHeaderBytes: 16384,
		TLSHandshakeTimeout: 10 * time.Second, ResponseHeaderTimeout: 15 * time.Second}
}
func run(args []string, input io.Reader, out io.Writer) error {
	if len(args) == 0 || (len(args) == 1 && args[0] == "sample") {
		s := scope{"sample", "native", "/ocfd-lab-" + strings.Repeat("a", 32)}
		fmt.Fprintln(out, "Offline synthetic verification")
		return capture(context.Background(), s, "fixture.invalid", "sample", &fixture{}, out)
	}
	if len(args) != 1 || (args[0] != "scope" && (!enabled || args[0] != "capture")) {
		return catalog.Stop
	}
	limited := &io.LimitedReader{R: input, N: 4097}
	in := bufio.NewScanner(limited)
	next := func() string {
		if !in.Scan() {
			return ""
		}
		return in.Text()
	}
	s := scope{next(), next(), next()}
	if !s.valid() {
		return catalog.Stop
	}
	end := func() bool { return !in.Scan() && in.Err() == nil && limited.N > 0 }
	if args[0] == "scope" {
		if !end() {
			return catalog.Stop
		}
		fmt.Fprintln(out, s.seal())
		return nil
	}
	if next() != confirmation+" "+s.seal() {
		return catalog.Stop
	}
	email, pass := next(), next()
	if !end() {
		return catalog.Stop
	}
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	t := transport()
	defer t.CloseIdleConnections()
	return capture(ctx, s, email, pass, t, out)
}
func legacyMain() {
	if run(os.Args[1:], os.Stdin, os.Stdout) != nil {
		fmt.Fprintln(os.Stderr, catalog.Stop)
		os.Exit(1)
	}
}
