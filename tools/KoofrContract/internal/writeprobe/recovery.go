//go:build writelab && !metadata28

package writeprobe

import (
	"context"
	"crypto/sha256"
	"crypto/tls"
	"encoding/hex"
	"net"
	"net/http"
	"net/netip"
	"net/url"
	"slices"
	"strings"
	"time"
)

// Recovery has one route and no arbitrary URL, method or directory argument.
// Its connection never escapes to a general workspace command dispatcher.
type Recovery struct {
	Config        Config
	Account       [32]byte
	Mount         string
	TestTransport *http.Transport
	Destination   string
	ServerKey     string
	Active        func() bool
}

func (a Recovery) open(ctx context.Context) (*Workspace, error) {
	c := a.Config
	if !root.MatchString(c.Root) || !identifier.MatchString(a.Mount) || a.Account == zero ||
		a.Account == c.ProtectedAccount || c.ProtectedAccount == zero || !identifier.MatchString(c.ProtectedMount) ||
		c.ProtectedMount == a.Mount || c.Reserve == nil || c.Record == nil || c.Email == "" || len(c.Password) < 8 ||
		strings.ContainsAny(c.Email, ":\r\n") || strings.ContainsAny(c.Password, "\r\n") {
		return nil, invalid
	}
	p := endpoint(c)
	t := p.transport.(*http.Transport)
	if a.Destination != "" || a.Active != nil {
		addr, e := netip.ParseAddrPort(a.Destination)
		if a.TestTransport != nil || a.Active == nil || !a.Active() || e != nil || addr.Port() != 443 || !addr.Addr().Is4() ||
			addr.Addr().IsPrivate() || !addr.Addr().IsGlobalUnicast() {
			return nil, invalid
		}
		key, e := hex.DecodeString(a.ServerKey)
		if e != nil || len(key) != 32 {
			return nil, invalid
		}
		t.TLSClientConfig.VerifyConnection = func(state tls.ConnectionState) error {
			if !a.Active() || len(state.VerifiedChains) == 0 || len(state.PeerCertificates) == 0 || sha256.Sum256(state.PeerCertificates[0].RawSubjectPublicKeyInfo) != [32]byte(key) {
				return invalid
			}
			return nil
		}
		t.Proxy = nil
		t.TLSClientConfig.ServerName = "app.koofr.net"
		t.DialContext = func(ctx context.Context, network, target string) (net.Conn, error) {
			if network != "tcp" || target != "app.koofr.net:443" || !a.Active() {
				return nil, invalid
			}
			conn, err := (&net.Dialer{Timeout: 8 * time.Second}).DialContext(ctx, "tcp4", addr.String())
			if err != nil {
				return nil, err
			}
			if !a.Active() || conn.RemoteAddr().String() != addr.String() {
				conn.Close()
				return nil, invalid
			}
			return conn, nil
		}
	}
	if a.TestTransport != nil {
		if c.Email != "test@example.invalid" || c.Password != "fixture-only" || a.Mount != "fixture" {
			return nil, invalid
		}
		t = a.TestTransport.Clone()
	}
	t.DisableKeepAlives = true
	stats := &Metrics{}
	p.transport = transport23{t, stats}
	user, err := p.read(ctx, "user", "/api/v2/user")
	uid := value[string](user["id"])
	if err != nil || !identifier.MatchString(uid) || sha256.Sum256([]byte(uid)) != a.Account || !eq(user["email"], c.Email) {
		return nil, invalid
	}
	mounts, err := p.read(ctx, "mounts", "/api/v2/mounts")
	list := value[[]object](mounts["mounts"])
	if err != nil || len(mounts) != 1 || len(list) != 1 || !eq(list[0]["id"], a.Mount) || !native(list[0], uid, c.Email) {
		return nil, invalid
	}
	base := "/api/v2/mounts/" + a.Mount
	mount, err := p.read(ctx, "detail", base)
	total, used := value[int64](mount["spaceTotal"]), value[int64](mount["spaceUsed"])
	if err != nil || !native(mount, uid, c.Email) || !eq(mount["id"], a.Mount) || !eq(mount["spaceUsed"], used) ||
		!eq(mount["overQuota"], false) || !eq(mount["almostOverQuota"], false) || used < 0 || used > 129 || total < 128 || total-used < 64 {
		return nil, invalid
	}
	shared, err := p.read(ctx, "shared", "/api/v2/shared")
	if err != nil || !empty(shared, false) {
		return nil, invalid
	}
	return &Workspace{p, a.Mount, base + "/files/", c.Root + "/library23", t, stats}, nil
}

// Only immediate children are being checked. This does not attest to
// unrelated subtrees or supply a snapshot or an atomic absence condition.
func (a Recovery) Create(ctx context.Context, expected Catalog, held Member, r LibraryRequest,
	authorize func() error, record func(PostEvidence) error) (Catalog, []byte, error) {
	if r.Kind != "create" || !r.Validate(expected, true) || strings.Contains(r.Path, "/") ||
		len(r.Data) == 0 || len(r.Data) > 1<<20 || expected[held.Path] != held || held.Dir || held.Path == "" || authorize == nil || record == nil {
		return nil, nil, invalid
	}
	r.Data = slices.Clone(r.Data)
	top := Catalog{}
	for k, v := range expected {
		if !strings.Contains(k, "/") {
			top[k] = v
		}
	}
	first, e := a.open(ctx)
	if e != nil {
		return nil, nil, e
	}
	defer first.Close()
	if _, e = first.ListTop(ctx, top); e != nil || first.Stat(ctx, held) != nil || authorize() != nil {
		return nil, nil, invalid
	}
	ok, e := first.send(ctx, r, record)
	if e != nil || !ok {
		return nil, nil, invalid
	}
	second, e := a.open(ctx)
	if e != nil {
		return nil, nil, e
	}
	defer second.Close()
	top[r.Path] = r.Target()
	observed, e := second.ListTop(ctx, top)
	if e != nil || second.Stat(ctx, held) != nil {
		return nil, nil, invalid
	}
	member := observed[r.Path]
	data, e := second.Read(ctx, member)
	if e != nil || !slices.Equal(data, r.Data) {
		return nil, nil, invalid
	}
	return observed, data, nil
}

func (w *Workspace) ListTop(ctx context.Context, expected Catalog) (Catalog, error) {
	return w.subtree(ctx, expected, "", false)
}

// ObservePair takes a fresh look at an unresolved pair. No retry, creation,
// historical inference or alternate name lookup. The list must agree with
// the original immediate members plus exactly one known candidate.
func (a Recovery) ObservePair(ctx context.Context, expected Catalog, held Member, pair [2]LibraryRequest) (int, error) {
	for _, r := range pair {
		if r.Kind != "create" || r.Prior != nil || !r.Validate(expected, true) || strings.Contains(r.Path, "/") ||
			len(r.Data) != 36 || Hash(r.Data) != r.SHA256 || r.Path != pair[0].Path {
			return -1, invalid
		}
	}
	if held.Dir || held.Path == "" || expected[held.Path] != held || pair[0].Target().MD5 == pair[1].Target().MD5 {
		return -1, invalid
	}
	w, e := a.open(ctx)
	if e != nil {
		return -1, e
	}
	defer w.Close()
	o, err := w.p.read(ctx, "library-list", w.base+"list?path="+url.QueryEscape(w.rootPath))
	rows := value[[]object](o["files"])
	top := Catalog{}
	for k, m := range expected {
		if !strings.Contains(k, "/") {
			top[k] = m
		}
	}
	if err != nil || len(o) != 1 || len(rows) != len(top)+1 || len(rows) > 100 {
		return -1, invalid
	}
	var target Member
	lane := -1
	for _, f := range rows {
		k := value[string](f["name"])
		if k == pair[0].Path {
			if lane != -1 {
				return -1, invalid
			}
			for i, r := range pair {
				if m, e := w.row(f, r.Target()); e == nil {
					target, lane = m, i
				}
			}
			if lane < 0 {
				return -1, invalid
			}
			continue
		}
		m, ok := top[k]
		if !ok || m.Path != k {
			return -1, invalid
		}
		if _, e := w.row(f, m); e != nil {
			return -1, invalid
		}
		delete(top, k)
	}
	if len(top) != 0 || lane < 0 || w.Stat(ctx, held) != nil {
		return -1, invalid
	}
	data, e := w.Read(ctx, target)
	if e != nil || !slices.Equal(data, pair[lane].Data) {
		return -1, invalid
	}
	return lane, nil
}
