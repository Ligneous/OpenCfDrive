//go:build metaread || rangeread

package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"strings"
	"unicode"

	"example.org/koofrcontract/internal/catalog"
	"example.org/koofrcontract/internal/strict"
)

// Incompatible with either old capture build tag. The legacy CLI is unreachable.
const enabled = false

type grant struct {
	scope
	email, password string
}

// The private launcher independently pins account, owner, root, binary and budgets.
// This digest detects mix-ups between those inputs, not a malicious local caller.
func (g grant) sealFor(image string) string {
	material := strings.Join([]string{"NativeMetadata/v1", image, g.email, g.user, g.mount, g.folder,
		"GET6:identity,mount,listing-before,info-empty,info-original,listing-after"}, "\n")
	return fmt.Sprintf("%x", sha256.Sum256([]byte(material)))
}

func parseGrant(in io.Reader, image string) (grant, bool) {
	return parseBoundGrant(in, image, func(g grant) string { return g.sealFor(image) })
}

func parseBoundGrant(in io.Reader, image string, seal func(grant) string) (grant, bool) {
	b, err := io.ReadAll(io.LimitReader(in, 4097))
	defer clear(b)
	if err != nil || len(b) > 4096 || !strict.UniqueJSON(b) {
		return grant{}, false
	}
	var v map[string]string
	if json.Unmarshal(b, &v) != nil || len(v) != 6 {
		return grant{}, false
	}
	g := grant{scope{v["user"], v["mount"], v["root"]}, v["email"], v["password"]}
	if !g.valid() || len(image) != 64 || g.email == "" || len(g.email) > 254 || strings.Contains(g.email, ":") ||
		strings.IndexFunc(g.email, unicode.IsSpace) >= 0 || strings.IndexFunc(g.email, unicode.IsControl) >= 0 ||
		strings.Count(g.email, "@") != 1 || len(g.password) == 0 || len(g.password) > 1024 ||
		strings.IndexFunc(g.password, unicode.IsControl) >= 0 || v["scope"] != seal(g) {
		return grant{}, false
	}
	return g, true
}

type outcome struct {
	result, field string
	paths         [2]string
	calls         int
	bytes         int64
}

func blank() outcome {
	return outcome{result: "input", field: "none", paths: [2]string{"none", "none"}}
}

func (o outcome) print(out io.Writer) {
	fmt.Fprintf(out, "result=%s requests=%d bytes=%d empty=%s original=%s field=%s\n", o.result, o.calls, o.bytes, o.paths[0], o.paths[1], o.field)
}

// The transport counts application requests, not TCP connection attempts.
// No cookie jar, redirects, retries or alternative hosts. Use the same strict
// response reader as the diagnostic, but never emit raw SDK diagnostics.
type metered struct {
	next    http.RoundTripper
	targets []string
	o       *outcome
}

func (m metered) RoundTrip(r *http.Request) (*http.Response, error) {
	i := m.o.calls
	if i >= 8 || i >= len(m.targets) || r.Method != "GET" || r.URL.String() != origin+m.targets[i] ||
		r.URL.RequestURI() != m.targets[i] || r.URL.Opaque != "" || r.Host != r.URL.Host || r.Body != nil ||
		r.ContentLength != 0 || len(r.Header) != 3 || r.Header.Get("Accept") != "application/json" ||
		r.Header.Get("User-Agent") != "go koofrclient" || !strings.HasPrefix(r.Header.Get("Authorization"), "Basic ") {
		return nil, catalog.Stop
	}
	m.o.calls++
	res, err := m.next.RoundTrip(r)
	if err != nil {
		m.o.result = networkError(err)
		return nil, catalog.Stop
	}
	if res.StatusCode == 401 || res.StatusCode == 403 {
		m.o.result = "auth"
	}
	res.Body = meteredBody{res.Body, m.o}
	return res, nil
}

func networkError(err error) string {
	var e net.Error
	if errors.Is(err, context.DeadlineExceeded) || errors.As(err, &e) && e.Timeout() {
		return "timeout"
	}
	return "network"
}

type meteredBody struct {
	io.ReadCloser
	o *outcome
}

func (b meteredBody) Read(p []byte) (int, error) {
	n, err := b.ReadCloser.Read(p)
	b.o.bytes += int64(n)
	if err != nil && err != io.EOF {
		b.o.result = networkError(err)
	}
	return n, err
}

// A Path alias, explicit null or incompatible value cannot downgrade to target evidence.
func pathBasis(row fields, expected string) string {
	for key := range row {
		if key != "path" && strings.EqualFold(key, "path") {
			return ""
		}
	}
	if _, present := row["path"]; !present {
		return "target"
	}
	if eq(row, "path", expected) {
		return "server"
	}
	return ""
}

// A returned optional hint can disprove consistency, but its presence does
// not certify stable IDs, a revision or server-side snapshot isolation.
type hints struct{ id, version string }

func readHints(f fields) (hints, bool) {
	var h hints
	for key, value := range f {
		if strings.EqualFold(key, "id") || strings.EqualFold(key, "version") {
			if key != "id" && key != "version" {
				return hints{}, false
			}
			if jsonKind(value) == "number" {
				if bytes.ContainsAny(value, "-.eE") {
					return hints{}, false
				}
			} else if jsonKind(value) != "string" || eq(f, key, "") {
				return hints{}, false
			}
			if key == "id" {
				h.id = string(value)
			} else {
				h.version = string(value)
			}
		}
	}
	return h, true
}

func (h hints) conflicts(other hints) bool {
	return h.id != "" && other.id != "" && h.id != other.id ||
		h.version != "" && other.version != "" && h.version != other.version
}

func readMetadata(ctx context.Context, g grant, tr http.RoundTripper) outcome {
	return observe(ctx, g, tr, []int{0, 1, 2, 3, 4, 5}, nil)
}

// The metadata build only uses the original plan. The separately compiled
// content build repeats its selected info queries after the bounded sample.
func observe(ctx context.Context, g grant, tr http.RoundTripper, plan []int, sample func() string) outcome {
	o := blank()
	if !g.valid() || g.email == "" || g.password == "" {
		return o
	}
	parent := g.folder + "/catalog"
	targets := g.targets()
	order := make([]string, len(plan))
	for n, i := range plan {
		order[n] = targets[i]
	}
	wire := metered{tr, order, &o}
	var first map[string]catalog.Entry
	evidence := make(map[string]hints, catalog.Count)
	var observed [2]string
	var infoHints [2]hints
	for n, target := range wire.targets {
		i := plan[n]
		o.result = "protocol"
		limit := int64(16384)
		if i == 2 || i == 5 {
			limit = catalog.Limit
		}
		body, err := fetch(ctx, wire, g.email, g.password, "", target, min(limit, 2*catalog.Limit-o.bytes), io.Discard)
		if err != nil || ctx.Err() != nil {
			if ctx.Err() != nil {
				o.result = networkError(ctx.Err())
			}
			return o
		}
		f := parse(body)
		switch i {
		case 0:
			if !eq(f, "id", g.user) || !eq(f, "email", g.email) {
				o.result = "scope"
				return o
			}
		case 1:
			if !eq(f, "id", g.mount) || !eq(f, "isPrimary", true) || !eq(f, "isShared", false) || !eq(f, "online", true) ||
				!eq(f, "type", "device") || !eq(f, "origin", "hosted") || !eq(parse(f["owner"]), "id", g.user) ||
				!eq(parse(f["permissions"]), "READ", true) {
				o.result = "scope"
				return o
			}
			if !eq(f, "name", "Koofr") {
				o.result = "scope"
				o.field = "mount-name"
				return o
			}
		case 2, 5:
			o.result = "listing"
			c, err := catalog.Decode(body, parent)
			var rows []fields
			if err != nil || json.Unmarshal(f["files"], &rows) != nil || len(rows) != catalog.Count {
				return o
			}
			for j, e := range c.Files {
				h, valid := readHints(rows[j])
				// Only the known, recently created fixture may use this profile.
				// A plausible epoch in seconds cannot stand in for milliseconds.
				if !valid || e.Modified < 1000000000000 || !match(rows[j], e) || pathBasis(rows[j], parent+"/"+e.Name) == "" {
					return o
				}
				if i == 5 && (!match(rows[j], first[e.Name]) || h != evidence[e.Name]) {
					o.result = "changed"
					return o
				}
				evidence[e.Name] = h
			}
			if i == 2 {
				first = c.Index()
			}
		case 3, 4:
			o.result = "object"
			name := [2]string{"empty", "original"}[i-3]
			entry := first[name]
			basis := pathBasis(f, parent+"/"+name)
			if basis == "" {
				o.field = "path"
				return o
			}
			for _, field := range []string{"name", "type", "size", "hash", "modified"} {
				if inspect(field, f[field], "", entry) != "match" {
					o.field = field
					return o
				}
			}
			if !match(f, entry) {
				return o
			}
			h, valid := readHints(f)
			if !valid || h.conflicts(evidence[name]) ||
				(observed[i-3] != "" && (observed[i-3] != basis || infoHints[i-3] != h)) {
				o.result = "changed"
				return o
			}
			observed[i-3], infoHints[i-3] = basis, h
			if sample != nil && i == 4 && n+1 < len(plan) && plan[n+1] != 5 {
				if failure := sample(); failure != "" {
					o.result = failure
					return o
				}
			}
		}
	}
	if ctx.Err() != nil {
		o.result = networkError(ctx.Err())
		return o
	}
	if o.calls != len(plan) {
		o.result = "protocol"
		return o
	}
	// Publish evidence only after the second complete fixture comparison.
	o.paths = observed
	o.result = "ok"
	return o
}

func pinnedImage() string {
	if stat, err := os.Stdin.Stat(); err != nil || stat.Mode()&os.ModeNamedPipe == 0 {
		return ""
	}
	path, err := os.Executable()
	if err != nil {
		return ""
	}
	f, err := os.Open(path)
	if err != nil {
		return ""
	}
	h := sha256.New()
	_, err = io.Copy(h, f)
	f.Close()
	if err != nil {
		return ""
	}
	return fmt.Sprintf("%x", h.Sum(nil))
}
