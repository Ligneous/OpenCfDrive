//go:build writelab

package writeprobe

import (
	"bytes"
	"context"
	"crypto/md5"
	"crypto/sha256"
	"crypto/tls"
	"encoding/json"
	"errors"
	"example.org/koofrcontract/internal/strict"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/http/httptrace"
	"net/url"
	"path"
	"regexp"
	"slices"
	"strings"
	"sync/atomic"
	"time"
)

type Member struct {
	Path           string
	Dir            bool
	Size, Modified int64
	MD5, SHA256    string
}

type Catalog map[string]Member
type LibraryRequest struct {
	Kind, ID, Path string
	Prior          *Member
	Data           []byte
	SHA256         string
}

var component = regexp.MustCompile("^[A-Za-z0-9_\\-\\x{4e00}-\\x{9fff}][A-Za-z0-9_ .\\-\\x{4e00}-\\x{9fff}]{0,79}$")
var device = regexp.MustCompile("(?i)^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$")

func SafeRelative(s string) bool {
	parts := strings.Split(s, "/")
	if len(parts) > 5 || len(s) > 200 {
		return false
	}
	for _, part := range parts {
		if !component.MatchString(part) || strings.TrimRight(part, " .") != part || device.MatchString(strings.TrimSpace(strings.Split(part, ".")[0])) {
			return false
		}
	}
	return true
}

func Hash(data []byte) string { return fmt.Sprintf("%x", sha256.Sum256(data)) }
func (r LibraryRequest) Target() Member {
	m := Member{Path: r.Path, Dir: r.Kind == "mkdir" || r.Kind == "initialize"}
	if !m.Dir {
		m.Size = int64(len(r.Data))
		m.MD5 = fmt.Sprintf("%x", md5.Sum(r.Data))
		m.SHA256 = Hash(r.Data)
	}
	return m
}

func (r LibraryRequest) Validate(c Catalog, initialized bool) bool {
	if r.Kind == "inspect" {
		entry, ok := c[r.Path]
		return initialized && ok && entry.Dir && entry.Path == r.Path && SafeRelative(r.Path) &&
			r.ID == "" && r.Prior == nil && r.Data == nil && r.SHA256 == ""
	}
	if r.Kind == "list" {
		return initialized && r.Path == "" && r.ID == "" && r.Prior == nil && len(r.Data) == 0 && r.SHA256 == ""
	}
	if r.Kind == "get" {
		v, ok := c[r.Path]
		return initialized && ok && !v.Dir && r.Prior != nil && *r.Prior == v && len(r.Data) == 0 && r.ID == "" && r.SHA256 == ""
	}
	if !regexp.MustCompile("^[0-9a-f]{32}$").MatchString(r.ID) {
		return false
	}
	if r.Kind == "initialize" {
		return !initialized && len(c) == 0 && r.Path == "" && r.Prior == nil && len(r.Data) == 0 && r.SHA256 == ""
	}
	if !initialized || !SafeRelative(r.Path) || len(r.Data) > 32<<20 {
		return false
	}
	if parent := path.Dir(r.Path); parent != "." && !c[parent].Dir {
		return false
	}
	for p := range c {
		if strings.EqualFold(p, r.Path) && p != r.Path {
			return false
		}
	}
	old, ok := c[r.Path]
	switch r.Kind {
	case "mkdir":
		return !ok && r.Prior == nil && len(r.Data) == 0 && r.SHA256 == ""
	case "create":
		return !ok && r.Prior == nil && r.SHA256 == Hash(r.Data)
	case "replace":
		return ok && !old.Dir && old.Modified > 0 && r.Prior != nil && *r.Prior == old && r.SHA256 == Hash(r.Data) && r.SHA256 != old.SHA256
	}
	return false
}

type Metrics struct {
	Requests, Connections, Reused int
	TLSms, HTTPms, ContentBytes   int64
}

// Reuse an HTTP/1.1 connection within one bounded command only. Go can
// retry a GET on a stale idle connection. Refuse a second getConn before
// it can send any bytes. POST bodies have no replay closure.
type transport23 struct {
	t *http.Transport
	m *Metrics
}

func (t transport23) RoundTrip(req *http.Request) (*http.Response, error) {
	if req.URL.Scheme != "https" || req.URL.Host != "app.koofr.net" || req.Host != "app.koofr.net" || req.URL.User != nil {
		return nil, invalid
	}
	start := time.Now()
	var attempts atomic.Int32
	var tlsStart time.Time
	ctx, cancel := context.WithCancel(req.Context())
	trace := &httptrace.ClientTrace{
		GetConn: func(string) {
			if attempts.Add(1) != 1 {
				cancel()
			}
		},
		TLSHandshakeStart: func() { tlsStart = time.Now() },
		TLSHandshakeDone:  func(tls.ConnectionState, error) { t.m.TLSms += time.Since(tlsStart).Milliseconds() },
		GotConn: func(c httptrace.GotConnInfo) {
			if c.Reused {
				t.m.Reused++
			} else {
				t.m.Connections++
			}
		},
	}
	t.m.Requests++
	res, e := t.t.RoundTrip(req.WithContext(httptrace.WithClientTrace(ctx, trace)))
	t.m.HTTPms += time.Since(start).Milliseconds()
	if e != nil {
		cancel()
		return nil, e
	}
	res.Body = &boundedResponse{res.Body, cancel}
	return res, nil
}

type boundedResponse struct {
	io.ReadCloser
	cancel context.CancelFunc
}

func (b *boundedResponse) Close() error { err := b.ReadCloser.Close(); b.cancel(); return err }

type Workspace struct {
	p              probe
	mount          string
	base, rootPath string
	transport      *http.Transport
	Stats          *Metrics
}

type LibraryPool struct{ t *http.Transport }

func (p *LibraryPool) Close() {
	if p.t != nil {
		p.t.CloseIdleConnections()
		p.t = nil
	}
}
func ConnectLibrary(ctx context.Context, c Config, prior Evidence, since int64, initialized bool, pool ...*LibraryPool) (*Workspace, error) {
	if prior.Account == zero || !identifier.MatchString(prior.Mount) || since <= 0 {
		return nil, invalid
	}
	c.libraryRoot = initialized
	c.expanded = len(pool) > 0 && pool[0] != nil
	c.session = &Inventory{Step: 9}
	c.marker = &Deletion{State: 2}
	c.scheduled = true
	c.auditSince = since
	if initialized {
		// Only a library anchored to the completed historical removal.
		c.agedMarker = new(int64)
	}
	p := endpoint(c)
	t := p.transport.(*http.Transport)
	t.DisableKeepAlives = false
	t.MaxIdleConnsPerHost = 1
	t.IdleConnTimeout = 20 * time.Second
	t.ForceAttemptHTTP2 = false
	if len(pool) == 1 && pool[0] != nil {
		if pool[0].t == nil {
			pool[0].t = t
		} else {
			t = pool[0].t
		}
	}
	stats := &Metrics{}
	p.transport = transport23{t, stats}
	e, err := p.inspect(ctx, prior.Account, prior.Mount, 3)
	if err != nil || e.Recovery != prior.Recovery || c.marker.Current <= 0 ||
		c.marker.Trash == zero && (c.agedMarker == nil || *c.agedMarker == 0) {
		t.CloseIdleConnections()
		return nil, errors.New("account-or-scope")
	}
	return &Workspace{p, prior.Mount, "/api/v2/mounts/" + prior.Mount + "/files/", c.Root + "/library23", t, stats}, nil
}
func (w *Workspace) Close() { w.transport.CloseIdleConnections() }

func (w *Workspace) row(f object, m Member) (Member, error) {
	key := w.rootPath + "/" + m.Path
	if !bound(f, key) || !eq(f["name"], path.Base(key)) {
		return Member{}, invalid
	}
	if m.Dir {
		if !eq(f["type"], "dir") {
			return Member{}, invalid
		}
		return m, nil
	}
	ms := value[int64](f["modified"])
	if !eq(f["type"], "file") || !eq(f["hash"], m.MD5) || !eq(f["size"], m.Size) || !eq(f["modified"], ms) || ms < 1000000000000 || ms > time.Now().Add(time.Minute).UnixMilli() || m.Modified != 0 && ms != m.Modified {
		return Member{}, invalid
	}
	m.Modified = ms
	return m, nil
}

// Enumerate actual server rows. Only independently registered objects
// may be read. A missing, unexpected or duplicate row stops the command.
func (w *Workspace) List(ctx context.Context, expected Catalog) (Catalog, error) {
	return w.subtree(ctx, expected, "", true)
}

// Read-only observation. Bind the selected directory independently. Never
// replace the journal's complete catalog with this scoped projection.
func (w *Workspace) Inspect(ctx context.Context, expected Catalog, prefix string) (Catalog, error) {
	anchor := expected[prefix]
	if !anchor.Dir || anchor.Path != prefix || w.Stat(ctx, anchor) != nil {
		return nil, invalid
	}
	selected := Catalog{}
	for key, m := range expected {
		if strings.HasPrefix(key, prefix+"/") {
			selected[key] = m
		}
	}
	rows, err := w.subtree(ctx, selected, prefix, true)
	if err != nil {
		return nil, err
	}
	rows[prefix] = anchor
	return rows, nil
}

// File reads have no authority to publish a replacement inventory. Check
// every immediate sibling, then independently stat before and after get.
func (w *Workspace) Parent(ctx context.Context, expected Catalog, key string) (Catalog, error) {
	if !SafeRelative(key) || expected[key].Path != key || expected[key].Dir {
		return nil, invalid
	}
	parent := path.Dir(key)
	if parent != "." && !expected[parent].Dir {
		return nil, invalid
	}
	subset := Catalog{}
	for k, v := range expected {
		if path.Dir(k) == parent {
			subset[k] = v
		}
	}
	if parent == "." {
		parent = ""
	}
	return w.subtree(ctx, subset, parent, false)
}

func (w *Workspace) subtree(ctx context.Context, expected Catalog, start string, recursive bool) (Catalog, error) {
	dirs := []string{start}
	got := Catalog{}
	for len(dirs) > 0 {
		dir := dirs[0]
		dirs = dirs[1:]
		target := path.Join(w.rootPath, dir)
		o, err := w.p.read(ctx, "library-list", w.base+"list?path="+url.QueryEscape(target))
		rows := value[[]object](o["files"])
		if err != nil || len(o) != 1 || rows == nil || len(rows) > 100 {
			return nil, errors.New("list")
		}
		for _, f := range rows {
			leaf := value[string](f["name"])
			if !SafeRelative(leaf) || strings.Contains(leaf, "/") {
				return nil, invalid
			}
			key := path.Join(dir, leaf)
			m, ok := expected[key]
			if !ok || m.Path != key || got[key].Path != "" {
				return nil, errors.New("unexpected-member")
			}
			member, e := w.row(f, m)
			if e != nil {
				return nil, errors.New("list-version")
			}
			got[key] = member
			if recursive && member.Dir {
				dirs = append(dirs, key)
			}
		}
	}
	if len(got) != len(expected) {
		return nil, errors.New("omission")
	}
	return got, nil
}
func (w *Workspace) Stat(ctx context.Context, m Member) error {
	if !SafeRelative(m.Path) {
		return invalid
	}
	row, e := w.p.read(ctx, "library-info", w.base+"info?path="+url.QueryEscape(w.rootPath+"/"+m.Path))
	if e != nil {
		return e
	}
	v, e := w.row(row, m)
	if e != nil || v != m {
		return errors.New("stat-version")
	}
	return nil
}
func (w *Workspace) Read(ctx context.Context, m Member) ([]byte, error) {
	if m.Dir || m.Size < 0 || m.Size > 32<<20 || w.Stat(ctx, m) != nil {
		return nil, invalid
	}
	p := w.p
	p.libraryBytes = int(m.Size)
	data, e := p.get(ctx, "library-content", "/content"+w.base+"get?path="+url.QueryEscape(w.rootPath+"/"+m.Path), true)
	if e != nil {
		return nil, e
	}
	w.Stats.ContentBytes += int64(len(data))
	if int64(len(data)) != m.Size || Hash(data) != m.SHA256 || fmt.Sprintf("%x", md5.Sum(data)) != m.MD5 || w.Stat(ctx, m) != nil {
		return nil, errors.New("read-version")
	}
	return data, nil
}

func (w *Workspace) Send(ctx context.Context, req LibraryRequest) (bool, error) {
	return w.send(ctx, req, nil)
}

type PostEvidence struct {
	Code     int
	Bytes    int
	Body     [32]byte
	Complete bool
	Payload  []byte
}

func (w *Workspace) send(ctx context.Context, req LibraryRequest, observe func(PostEvidence) error) (bool, error) {
	if metadataOnly {
		return false, invalid
	}
	dest := w.rootPath
	if req.Kind != "initialize" {
		if !SafeRelative(req.Path) {
			return false, invalid
		}
		dest += "/" + req.Path
	}
	leaf := path.Base(dest)
	var buf bytes.Buffer
	offset := 0
	media := "application/json"
	route := w.base + "folder?" + url.Values{"path": {path.Dir(dest)}}.Encode()
	if req.Target().Dir {
		if e := json.NewEncoder(&buf).Encode(map[string]string{"name": leaf}); e != nil {
			return false, e
		}
	} else {
		if !slices.Contains([]string{"create", "replace"}, req.Kind) || req.SHA256 != Hash(req.Data) || len(req.Data) > 32<<20 {
			return false, invalid
		}
		q := url.Values{"path": {path.Dir(dest)}, "filename": {leaf}, "autorename": {"false"}, "info": {"true"}}
		if req.Kind == "replace" {
			m := req.Prior
			if m == nil || m.Path != req.Path || m.Dir || m.Modified <= 0 || m.MD5 == "" {
				return false, invalid
			}
			q.Set("overwriteIfHash", m.MD5)
			q.Set("overwriteIfSize", fmt.Sprint(m.Size))
			q.Set("overwriteIfModified", fmt.Sprint(m.Modified))
		} else if req.Prior != nil {
			return false, invalid
		}
		route = "/content" + w.base + "put?" + q.Encode()
		form := multipart.NewWriter(&buf)
		part, e := form.CreateFormFile("file", leaf)
		if e != nil {
			return false, e
		}
		offset = buf.Len()
		if _, e = part.Write(req.Data); e != nil || form.Close() != nil {
			return false, invalid
		}
		media = form.FormDataContentType()
	}
	post, e := http.NewRequestWithContext(ctx, "POST", w.p.origin+route, &buf)
	if e != nil || post.URL.RequestURI() != route {
		return false, invalid
	}
	post.GetBody = nil
	if w.p.Progress != nil && !req.Target().Dir {
		post.Body = io.NopCloser(&trafficReader{r: post.Body, send: true, offset: offset, limit: len(req.Data), report: w.p.Progress})
	}
	post.SetBasicAuth(w.p.Email, w.p.Password)
	post.Header.Set("Content-Type", media)
	post.Header.Set("Accept-Encoding", "identity")
	post.Header.Set("User-Agent", "go koofrclient")
	if w.p.Reserve(16384) != nil {
		return false, errors.New("post-reserve")
	}
	res, e := w.p.transport.RoundTrip(post)
	if e != nil {
		return false, errors.New("post-transport")
	}
	defer res.Body.Close()
	if observe != nil && observe(PostEvidence{Code: res.StatusCode}) != nil {
		return false, invalid
	}
	raw, e := io.ReadAll(io.LimitReader(res.Body, 16384))
	if observe != nil && observe(PostEvidence{res.StatusCode, len(raw), sha256.Sum256(raw), e == nil && len(raw) < 16384 && (res.ContentLength < 0 || res.ContentLength == int64(len(raw))), raw}) != nil {
		return false, invalid
	}
	if w.p.Record(int64(len(raw))) != nil || len(raw) >= 16384 || e != nil || res.Uncompressed || len(res.Trailer) != 0 || res.ContentLength >= 0 && int64(len(raw)) != res.ContentLength {
		return false, errors.New("post-response")
	}
	for _, k := range []string{"Content-Encoding", "Content-Range", "Location", "Trailer"} {
		if len(res.Header.Values(k)) != 0 {
			return false, invalid
		}
	}
	if res.StatusCode == 400 || res.StatusCode == 409 || res.StatusCode == 412 {
		return false, nil
	}
	if res.StatusCode != 200 && res.StatusCode != 201 {
		return false, errors.New("post-status")
	}
	if req.Target().Dir && len(raw) == 0 {
		return true, nil
	}
	var f object
	if !strict.UniqueJSON(raw) || json.Unmarshal(raw, &f) != nil || f == nil || !bound(f, dest) || f["error"] != nil {
		return false, invalid
	}
	if req.Target().Dir {
		return (f["name"] == nil || eq(f["name"], leaf)) && (f["type"] == nil || eq(f["type"], "dir")), nil
	}
	if !eq(f["name"], leaf) || !eq(f["size"], len(req.Data)) || !eq(f["hash"], req.Target().MD5) || f["type"] != nil && !eq(f["type"], "file") {
		return false, errors.New("receipt")
	}
	return true, nil
}
