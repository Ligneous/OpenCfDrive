// The default build is locked. The separate phasea build accepts only a
// locally reviewed metadata scope. Never pass account data as arguments.
package main

import (
	"bufio"
	"bytes"
	"crypto/md5"
	"crypto/sha256"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"regexp"
	"strings"
	"time"

	sdk "github.com/koofr/go-koofrclient"
)

const origin = "https://app.koofr.net"

var stopped = errors.New("stop and inspect the isolated fixture")

type scope struct{ action, user, mount, kind, folder string }

func (s scope) seal() string {
	return fmt.Sprintf("%x", sha256.Sum256([]byte(strings.Join([]string{s.action, s.user, s.mount, s.kind, s.folder}, "\n"))))
}

func (s scope) valid() bool {
	id := regexp.MustCompile("^[A-Za-z0-9_-]{1,128}$")
	return allowed(s) && id.MatchString(s.user) && id.MatchString(s.mount) && id.MatchString(s.kind) &&
		regexp.MustCompile("^/ocfd-lab-[0-9a-f]{32}$").MatchString(s.folder) &&
		regexp.MustCompile("^(read|delete|replace|deny-delete|deny-replace|nonempty|empty)$").MatchString(s.action)
}

type audit struct {
	next   http.RoundTripper
	host   string
	route  map[string]string
	trace  io.Writer
	writes int
}

func (a *audit) RoundTrip(req *http.Request) (*http.Response, error) {
	u := req.URL
	label := a.route[req.Method+" "+u.RequestURI()]
	if label == "" || u.Scheme != "https" || "https://"+u.Host != a.host || req.Host != u.Host || u.User != nil ||
		req.Header.Get("Range") != "" || u.Fragment != "" || (u.Opaque != "" && u.Path != "") {
		return nil, stopped
	}
	if req.Method == "GET" {
		if req.Body != nil || req.ContentLength != 0 {
			return nil, stopped
		}
	} else {
		if a.writes != 0 {
			return nil, stopped
		}
		a.writes++
	}
	res, err := a.next.RoundTrip(req)
	if err != nil {
		fmt.Fprintf(a.trace, "%s %s unknown\n", req.Method, label)
		return nil, stopped
	}
	defer res.Body.Close()
	const max = 4 << 20
	b, err := io.ReadAll(io.LimitReader(res.Body, max+1))
	fmt.Fprintf(a.trace, "%s %s status=%d response_bytes=%d request_bytes=%d\n", req.Method, label, res.StatusCode, len(b), req.ContentLength)
	if err != nil || len(b) > max || res.StatusCode != 200 || res.Header.Get("Content-Range") != "" {
		return nil, stopped
	}
	if req.Method == "GET" {
		if strings.TrimSpace(strings.SplitN(res.Header.Get("Content-Type"), ";", 2)[0]) != "application/json" || !uniqueJSON(b) {
			return nil, stopped
		}
		if label == "mount" {
			var flags struct {
				Shared *bool `json:"isShared"`
			}
			if json.Unmarshal(b, &flags) != nil || flags.Shared == nil || *flags.Shared {
				return nil, stopped
			}
		}
		if label == "listing" {
			var wrapper map[string]json.RawMessage
			var entries struct {
				Files []struct {
					Size *int64
					Type string
				}
			}
			if json.Unmarshal(b, &entries) != nil {
				return nil, stopped
			}
			for _, f := range entries.Files {
				if f.Type == "file" && f.Size == nil {
					return nil, stopped
				}
			}
			if json.Unmarshal(b, &wrapper) != nil || len(wrapper) != 1 || !bytes.HasPrefix(bytes.TrimSpace(wrapper["files"]), []byte("[")) {
				return nil, stopped
			}
		}
	}
	res.Body = io.NopCloser(bytes.NewReader(b))
	return res, nil
}

func digest(data string) string { return fmt.Sprintf("%x", md5.Sum([]byte(data))) }

func inspect(s scope, base string, transport http.RoundTripper, account, secret string, out io.Writer) error {
	if !s.valid() {
		return stopped
	}
	api := "/api/v2/mounts/" + s.mount + "/files/"
	prefix := s.folder + "/catalog"
	if s.action != "read" {
		prefix = s.folder + "/check"
	}
	routes := map[string]string{
		"GET /api/v2/user": "identity", "GET /api/v2/mounts/" + s.mount: "mount",
		"GET " + api + "list?path=" + url.QueryEscape(prefix): "listing",
	}
	gate := &audit{next: transport, host: base, route: routes, trace: out}
	c := sdk.NewKoofrClient(base, false)
	c.Client = &http.Client{Transport: gate, Timeout: 30 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return stopped }}
	h := http.Request{Header: make(http.Header)}
	h.SetBasicAuth(account, secret)
	auth := h.Header.Get("Authorization")
	c.Headers.Set("Authorization", auth)
	if s.action == "read" {
		gate.next = newReader(s, base, auth, transport)
	}
	u, err := c.UserInfo()
	if err != nil || u.Id != s.user || !strings.EqualFold(u.Email, account) {
		return stopped
	}
	m, err := c.MountsDetails(s.mount)
	if err != nil || m.Id != s.mount || !m.IsPrimary || m.IsShared || m.Owner.Id != u.Id || !m.Online || string(m.Type) != s.kind ||
		!m.Permissions.Read || (s.action != "read" && !m.Permissions.Write) {
		return stopped
	}
	rows, err := c.FilesList(s.mount, prefix)
	if err != nil {
		return stopped
	}
	if s.action == "read" {
		want := map[string]string{"original": "fixture-a", "empty": ""}
		for i := 0; i < 1001; i++ {
			key := fmt.Sprintf("entry-%06d", i)
			want[key] = key
		}
		for _, row := range rows {
			payload, ok := want[row.Name]
			if !ok || row.Type != "file" || row.Size != int64(len(payload)) || !strings.EqualFold(row.Hash, digest(payload)) {
				return stopped
			}
			delete(want, row.Name)
		}
		if len(want) != 0 || gate.writes != 0 {
			return stopped
		}
		fmt.Fprintln(out, "matched=1003 content_requests=0")
		return nil
	}

	return conditional(c, s, api, prefix, routes, gate, rows, out)
}

func run() error {
	if len(os.Args) != 2 || (os.Args[1] != "scope" && os.Args[1] != "check" && os.Args[1] != "run") {
		return stopped
	}
	in := bufio.NewScanner(os.Stdin)
	next := func() string {
		if !in.Scan() {
			return ""
		}
		return in.Text()
	}
	s := scope{next(), next(), next(), next(), next()}
	if !s.valid() {
		return stopped
	}
	if os.Args[1] == "scope" {
		fmt.Println(s.seal())
		return nil
	}
	if s.action != "read" || !authorized(s, next) {
		return stopped
	}
	if os.Args[1] == "check" {
		return nil
	}
	account, secret := next(), next()
	if account == "" || secret == "" || strings.ContainsAny(account, ":\r\n") {
		return stopped
	}
	// Do not reuse connections or permit automatic redirect and retry behaviour.
	transport := &http.Transport{DisableKeepAlives: true, TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12}}
	return inspect(s, origin, transport, account, secret, os.Stdout)
}
func main() {
	if run() != nil {
		fmt.Fprintln(os.Stderr, stopped)
		os.Exit(1)
	}
}
