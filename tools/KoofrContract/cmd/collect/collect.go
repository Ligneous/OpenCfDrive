// This process cannot accept socket requests. The caller supplies a reviewed
// scope via stdin. No client-supplied origin, relative URL or headers exist.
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
	sdk "github.com/koofr/go-koofrclient"
)

const origin = "https://app.koofr.net"

type scope struct{ user, mount, folder string }

func (s scope) valid() bool {
	id := regexp.MustCompile("^[A-Za-z0-9_-]{1,128}$")
	return id.MatchString(s.user) && id.MatchString(s.mount) && regexp.MustCompile("^/ocfd-lab-[a-f0-9]{32}$").MatchString(s.folder)
}
func (s scope) seal() string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte(strings.Join([]string{"B-read/v1", origin, "device", "hosted", s.user, s.mount, s.folder + "/catalog"}, "\n"))))
}

func capture(ctx context.Context, s scope, email, pass string, t http.RoundTripper, audit io.Writer) (catalog.Catalog, error) {
	var empty catalog.Catalog
	if !s.valid() || email == "" || pass == "" || strings.ContainsAny(email, ":\r\n") || strings.ContainsAny(pass, "\r\n") {
		return empty, catalog.Stop
	}
	mount := "/api/v2/mounts/" + s.mount
	left := int64(catalog.Limit)
	for i, target := range []string{"/api/v2/user", mount, mount + "/files/list?path=" + url.QueryEscape(s.folder+"/catalog")} {
		label := [...]string{"identity", "mount", "listing"}[i]
		req, err := http.NewRequestWithContext(ctx, "GET", origin+target, nil)
		if err != nil || req.URL.RequestURI() != target || ctx.Err() != nil {
			return empty, catalog.Stop
		}
		req.SetBasicAuth(email, pass)
		req.Header.Set("Accept", "application/json")
		req.Header.Set("User-Agent", "go koofrclient")
		// Direct RoundTrip cannot follow redirects. No SDK defaults or proxy fallback.
		res, err := t.RoundTrip(req)
		if err != nil {
			fmt.Fprintf(audit, "GET %s unknown\n", label)
			return empty, catalog.Stop
		}
		max := left
		if i < 2 {
			max = min(max, 16384)
		}
		media, _, _ := mime.ParseMediaType(res.Header.Get("Content-Type"))
		if res.StatusCode != 200 || len(res.Header.Values("Content-Type")) != 1 || media != "application/json" ||
			len(res.Header.Values("Content-Range")) != 0 || len(res.Header.Values("Content-Encoding")) != 0 || res.ContentLength > max {
			res.Body.Close()
			fmt.Fprintf(audit, "GET %s refused status=%d\n", label, res.StatusCode)
			return empty, catalog.Stop
		}
		b, err := io.ReadAll(io.LimitReader(res.Body, max+1))
		res.Body.Close()
		fmt.Fprintf(audit, "GET %s status=200 response_bytes=%d request_bytes=0\n", label, len(b))
		if err != nil || int64(len(b)) > max || ctx.Err() != nil || !strict.UniqueJSON(b) {
			return empty, catalog.Stop
		}
		left -= int64(len(b))
		switch i {
		case 0:
			var u struct{ ID, Email string }
			if json.Unmarshal(b, &u) != nil || u.ID != s.user || !strings.EqualFold(u.Email, email) {
				return empty, catalog.Stop
			}
		case 1:
			var m sdk.Mount
			var flags struct{ IsShared *bool }
			if json.Unmarshal(b, &m) != nil || json.Unmarshal(b, &flags) != nil || flags.IsShared == nil || *flags.IsShared ||
				m.Id != s.mount || m.Owner.Id != s.user || !m.IsPrimary || !m.Online || !m.Permissions.Read || m.Origin != "hosted" || string(m.Type) != "device" {
				return empty, catalog.Stop
			}
		case 2:
			return catalog.Decode(b, s.folder+"/catalog")
		}
	}
	return empty, catalog.Stop
}

func run() error {
	if len(os.Args) != 2 {
		return catalog.Stop
	}
	if os.Args[1] == "sample" {
		return json.NewEncoder(os.Stdout).Encode(catalog.Sample())
	}
	limited := &io.LimitedReader{R: os.Stdin, N: 4097}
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
	if os.Args[1] == "scope" {
		fmt.Println(s.seal())
		return nil
	}
	if !enabled || os.Args[1] != "capture" || next() != "READ "+s.seal() {
		return catalog.Stop
	}
	email, secret := next(), next()
	if in.Scan() || in.Err() != nil || limited.N == 0 {
		return catalog.Stop
	}
	ctx, end := context.WithTimeout(context.Background(), 45*time.Second)
	defer end()
	t := &http.Transport{DisableKeepAlives: true, DisableCompression: true, MaxConnsPerHost: 1,
		TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12}, MaxResponseHeaderBytes: 16384,
		TLSHandshakeTimeout: 10 * time.Second, ResponseHeaderTimeout: 15 * time.Second}
	c, err := capture(ctx, s, email, secret, t, os.Stderr)
	if err != nil {
		return err
	}
	return json.NewEncoder(os.Stdout).Encode(c)
}
func main() {
	if run() != nil {
		fmt.Fprintln(os.Stderr, catalog.Stop)
		os.Exit(1)
	}
}
