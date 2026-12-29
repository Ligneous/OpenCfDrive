// Package writeprobe observes the fixed first-use experiment independently of
// mutation responses. It cannot write, issue a permit or select a service.
package writeprobe

import (
	"context"
	"crypto/md5"
	"crypto/sha256"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"mime"
	"net/http"
	"net/url"
	"path"
	"regexp"
	"strings"
	"time"

	"example.org/koofrcontract/internal/strict"
)

// Count only payload bytes consumed by the transport. Envelope bytes
// and subsequent independent readback are separate from upload progress.
type trafficReader struct {
	r                io.Reader
	offset, limit, n int
	send             bool
	report           func(bool, int)
}

func (t *trafficReader) Read(b []byte) (int, error) {
	n, e := t.r.Read(b)
	previous := t.n
	t.n += n
	if n > 0 && t.n > t.offset && previous < t.offset+t.limit {
		t.report(t.send, min(t.limit, t.n-t.offset))
	}
	return n, e
}

type Config struct {
	expanded                              bool
	libraryRoot                           bool
	libraryBytes                          int
	Progress                              func(bool, int)
	session                               *Inventory
	auditSince                            int64
	agedMarker                            *int64
	marker                                *Deletion
	Retired                               []Retirement
	scheduled                             bool
	replaced                              bool
	modified                              *int64
	Email, Password, Root, ProtectedMount string
	ProtectedAccount                      [32]byte
	// The host reserves an upper bound before dispatch. The reservation must
	// survive missing receipts. Record reports consumed body bytes for audit.
	Reserve func(int64) error
	Record  func(int64) error
}

// ObserveEdit accepts just the two fixed scheduler states.
func ObserveEdit(ctx context.Context, c Config, account [32]byte, mount string, after bool) (Evidence, int64, error) {
	c.scheduled = after
	return ObserveOriginal(ctx, c, account, mount, true)
}

// ObserveOriginal never accepts a supplied filename, URL or arbitrary
// content. The timestamp comes from the server's matching list and stat.
func ObserveOriginal(ctx context.Context, c Config, account [32]byte, mount string, replaced bool) (Evidence, int64, error) {
	var ms int64
	c.replaced, c.modified = replaced, &ms
	e, err := Observe(ctx, c, account, mount, 3)
	if err != nil || ms <= 0 {
		if err != nil {
			return Evidence{}, 0, err
		}
		return Evidence{}, 0, invalid
	}
	return e, ms, nil
}

func (Config) String() string   { return "[write observer]" }
func (Config) GoString() string { return "[write observer]" }

type Evidence struct {
	Account        [32]byte
	Mount          string
	Tree, Recovery [32]byte
	At             int64
}

func (Evidence) String() string   { return "[private observation]" }
func (Evidence) GoString() string { return "[private observation]" }

var (
	identifier = regexp.MustCompile("^[a-z0-9_-]{1,128}$")
	root       = regexp.MustCompile("^/ocfd-lab-[a-f0-9]{32}$")
	zero       [32]byte
	invalid    = errors.New("observer-input")
)

type probe struct {
	Config
	origin    string
	transport http.RoundTripper
}

func endpoint(c Config) probe {
	return probe{c, "https://app.koofr.net", &http.Transport{
		TLSClientConfig:   &tls.Config{MinVersion: tls.VersionTLS12},
		DisableKeepAlives: true, DisableCompression: true, MaxConnsPerHost: 1,
		TLSHandshakeTimeout: 10 * time.Second, ResponseHeaderTimeout: 12 * time.Second, MaxResponseHeaderBytes: 16384,
	}}
}

// Discover only returns a candidate. Explicit authorization must separately
// bind that identity, mount and root before any mutation.
func Discover(ctx context.Context, c Config) (Evidence, error) {
	return endpoint(c).inspect(ctx, zero, "", 0)
}

// Observe never learns a new binding. Count is the exact expected prefix of
// root, check, original. Missing and extra items both stop the experiment.
func Observe(ctx context.Context, c Config, account [32]byte, mount string, count int) (Evidence, error) {
	if account == zero || mount == "" {
		return Evidence{}, invalid
	}
	return endpoint(c).inspect(ctx, account, mount, count)
}

func (p probe) get(ctx context.Context, label, target string, content bool) ([]byte, error) {
	if metadataOnly && (content || !strings.HasPrefix(target, "/api/")) {
		return nil, invalid
	}
	req, err := http.NewRequestWithContext(ctx, "GET", p.origin+target, nil)
	if err != nil || req.URL.RequestURI() != target || req.URL.Scheme != "https" || ctx.Err() != nil {
		return nil, invalid
	}
	req.SetBasicAuth(p.Email, p.Password)
	req.Header.Set("User-Agent", "go koofrclient")
	if label == "revision" || label == "versions" || label == "versions-repeat" {
		req.Header.Set("X-Koofr-Version", "2.1")
	}
	req.Header.Set("Accept-Encoding", "identity")
	limit := int64(16384)
	if content && label == "library-content" {
		limit = int64(p.libraryBytes) + 1
	} else if content && label == "session-content" && p.session != nil {
		limit = int64(len(p.session.expected)) + 1
	} else if content {
		limit = 10
	} else {
		req.Header.Set("Accept", "application/json")
	}
	charge := limit
	if content && charge == 16384 {
		charge++
	} // Distinguish a 16,383 byte file from metadata.
	if p.Reserve(charge) != nil {
		return nil, errors.New("read-budget")
	}
	// No redirect following. The library transport also rejects implicit retries.
	resp, err := p.transport.RoundTrip(req)
	fail := func(reason string) ([]byte, error) { return nil, errors.New(label + "-" + reason) }
	if err != nil {
		return fail("transport")
	}
	defer resp.Body.Close()
	if label == "removed-marker" || label == "removed-library" {
		// Only this exact target may be observed as absent. This endpoint
		// never supplies an absence proof on a failed list or auth error.
		if p.auditSince <= 0 || resp.StatusCode != 404 || resp.Uncompressed || resp.ContentLength >= limit || len(resp.Trailer) != 0 {
			return fail(fmt.Sprintf("status-%d", resp.StatusCode))
		}
		for _, k := range []string{"Content-Encoding", "Content-Range", "Location", "Link", "Trailer"} {
			if len(resp.Header.Values(k)) > 0 {
				return fail("header")
			}
		}
		raw, e := io.ReadAll(io.LimitReader(resp.Body, limit))
		if p.Record(int64(len(raw))) != nil || e != nil || int64(len(raw)) >= limit || resp.ContentLength >= 0 && int64(len(raw)) != resp.ContentLength || len(resp.Trailer) != 0 || ctx.Err() != nil {
			return fail("response")
		}
		return nil, nil
	}
	if resp.StatusCode != 200 {
		return fail(fmt.Sprintf("http-%d", resp.StatusCode))
	}
	for _, key := range []string{"Link", "Content-Encoding", "Content-Range", "Location", "Trailer"} {
		if len(resp.Header.Values(key)) != 0 {
			return fail("header-" + key)
		}
	}
	if resp.Uncompressed || len(resp.Trailer) != 0 || resp.ContentLength >= limit {
		return fail("envelope")
	}
	if content {
		if resp.ContentLength != limit-1 || len(resp.TransferEncoding) != 0 || resp.Header.Get("Content-Length") != fmt.Sprint(limit-1) {
			return fail("length")
		}
	} else {
		media, _, err := mime.ParseMediaType(resp.Header.Get("Content-Type"))
		if err != nil || media != "application/json" || len(resp.Header.Values("Content-Type")) != 1 {
			return fail("media")
		}
	}
	var src io.Reader = resp.Body
	if label == "library-content" && p.Progress != nil {
		src = &trafficReader{r: src, limit: p.libraryBytes, report: p.Progress}
	}
	b, err := io.ReadAll(io.LimitReader(src, limit))
	if p.Record(int64(len(b))) != nil {
		return nil, errors.New("read-journal")
	}
	if err != nil || ctx.Err() != nil || int64(len(b)) >= limit || len(resp.Trailer) != 0 ||
		(resp.ContentLength >= 0 && int64(len(b)) != resp.ContentLength) {
		return fail("body")
	}
	if !content && !strict.UniqueJSON(b) {
		return fail("json")
	}
	return b, nil
}

type object map[string]json.RawMessage

func value[T any](raw json.RawMessage) T {
	var v *T
	if json.Unmarshal(raw, &v) != nil || v == nil {
		var z T
		return z
	}
	return *v
}
func eq[T comparable](raw json.RawMessage, x T) bool {
	var v *T
	return json.Unmarshal(raw, &v) == nil && v != nil && *v == x
}

func (p probe) read(ctx context.Context, label, target string) (object, error) {
	b, err := p.get(ctx, label, target, false)
	if err != nil {
		return nil, err
	}
	f := value[object](b)
	if f == nil {
		return nil, errors.New(label + "-shape")
	}
	return f, nil
}

func (p probe) inspect(ctx context.Context, account [32]byte, mount string, count int) (Evidence, error) {
	var none Evidence
	if count < 0 || count > 3 || p.Reserve == nil || p.Record == nil || !root.MatchString(p.Root) ||
		!identifier.MatchString(p.ProtectedMount) || p.ProtectedAccount == zero || account == p.ProtectedAccount ||
		mount == p.ProtectedMount || (mount != "" && !identifier.MatchString(mount)) || (account == zero) != (mount == "") ||
		account == zero && count != 0 || len(p.Email) == 0 || len(p.Email) > 254 || len(p.Password) < 8 || len(p.Password) > 512 ||
		strings.ContainsAny(p.Email, ":\r\n\x00") || strings.ContainsAny(p.Password, "\r\n\x00") {
		return none, invalid
	}
	started := time.Now()
	ctx, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()
	user, err := p.read(ctx, "user", "/api/v2/user")
	if err != nil {
		return none, err
	}
	uid := value[string](user["id"])
	a := sha256.Sum256([]byte(uid))
	if !identifier.MatchString(uid) || a == p.ProtectedAccount || account != zero && a != account ||
		!eq(user["email"], p.Email) {
		return none, errors.New("identity")
	}

	mounts, err := p.read(ctx, "mounts", "/api/v2/mounts")
	if err != nil {
		return none, err
	}
	list := value[[]object](mounts["mounts"])
	if len(mounts) != 1 || len(list) != 1 {
		return none, errors.New("mount-count")
	}
	m := value[string](list[0]["id"])
	if !identifier.MatchString(m) || m == p.ProtectedMount || mount != "" && m != mount || !native(list[0], uid, p.Email) {
		return none, errors.New("mount-binding")
	}
	base := "/api/v2/mounts/" + m
	detail, err := p.read(ctx, "detail", base)
	if err != nil {
		return none, err
	}
	if !eq(detail["id"], m) || !native(detail, uid, p.Email) {
		return none, errors.New("mount-owner")
	}
	total := value[int64](detail["spaceTotal"])
	used := value[int64](detail["spaceUsed"])
	// Koofr mount capacity is in MiB. Allow rounding of the nine-byte
	// fixture but reject additional usage or any quota warning.
	if total < 128 || p.expanded && (used > total || total-used < 64) || !eq(detail["spaceUsed"], used) || used < 0 || used > 1 && (!p.libraryRoot || used > 17 && (!p.expanded || used > 129 || total-used < 64)) || count < 3 && used != 0 ||
		!eq(detail["overQuota"], false) || !eq(detail["almostOverQuota"], false) {
		return none, errors.New("mount-quota")
	}
	shared, err := p.read(ctx, "shared", "/api/v2/shared")
	if err != nil {
		return none, err
	}
	if !empty(shared, false) {
		return none, errors.New("shared-items")
	}
	if metadataOnly {
		// No recovery or whole-tree evidence is issued by the inspector.
		return Evidence{Account: a, Mount: m}, nil
	}
	// Candidate protocol observed in AeroFTP, outside the pinned Go SDK.
	// An unavailable route or uncertain page blocks enrollment.
	trash, err := p.read(ctx, "trash", "/api/v2.1/trash?pageSize=1000")
	if err != nil {
		return none, err
	}
	if p.marker != nil && p.marker.State == 2 {
		if !p.checkTrash(trash, m) {
			return none, errors.New("unverified trash entry " + shape(trash) + " " + p.trashKinds(trash, m))
		}
	} else if !empty(trash, true) {
		return none, errors.New("trash-items " + shape(trash))
	}
	recovery := sha256.Sum256([]byte(fmt.Sprintf("write-probe/v1/empty-trash/%d/%d", total, value[int64](trash["retentionDays"]))))
	tree, err := p.tree(ctx, base, count)
	if err != nil {
		return none, err
	}
	if ctx.Err() != nil {
		return none, errors.New("observer-timeout")
	}
	return Evidence{a, m, tree, recovery, started.Unix()}, nil
}

func native(d object, uid, email string) bool {
	owner := value[object](d["owner"])
	users := value[[]object](d["users"])
	groups := value[[]object](d["groups"])
	permissions := value[object](d["permissions"])
	return eq(d["type"], "device") && eq(d["origin"], "hosted") && eq(d["online"], true) &&
		eq(d["isPrimary"], true) && eq(d["isShared"], false) && eq(owner["id"], uid) &&
		eq(owner["email"], email) && len(users) == 1 && eq(users[0]["id"], uid) &&
		groups != nil && len(groups) == 0 && eq(permissions["OWNER"], true) && eq(permissions["READ"], true) &&
		eq(permissions["WRITE"], true) && eq(d["canWrite"], true) && eq(d["canUpload"], true)
}

func empty(d object, allowPage bool) bool {
	entries := value[[]object](d["files"])
	if entries == nil || len(entries) != 0 {
		return false
	}
	if len(d) == 1 {
		return true
	}
	if !allowPage {
		return false
	}
	if len(d) == 4 {
		// Additional fields observed on the dedicated empty account.
		// No mount references or continuation are expected in this form.
		mounts := value[object](d["mounts"])
		days := value[int64](d["retentionDays"])
		if mounts == nil || len(mounts) != 0 || days < 1 || days > 3650 {
			return false
		}
	} else if len(d) != 2 {
		return false
	}
	page := value[object](d["pageInfo"])
	return page != nil && (len(page) == 0 || len(page) == 1 && string(page["cursor"]) == "null")
}

// Report only known field labels and structural categories. Never echo
// arbitrary object names, strings, numbers or response text.
func shape(d object) string {
	describe := func(v object) string {
		out := ""
		other := len(v)
		for _, key := range []string{"files", "pageInfo", "cursor", "hasNextPage", "hasMore", "next", "total", "size", "count", "items", "trash", "spaceUsed", "spaceTotal", "pageSize", "limit", "offset", "deletedFiles", "entries", "nextCursor", "previousCursor", "isLastPage", "used", "totalCount", "totalSize", "maxSize", "mounts", "retentionDays", "days", "trashSize", "quota"} {
			raw, ok := v[key]
			if !ok {
				continue
			}
			other--
			kind := "present"
			switch string(raw) {
			case "null":
				kind = "null"
			case "false", "true", "0", "[]", "{}":
				kind = string(raw)
			case "\"\"":
				kind = "blank"
			default:
				if a := value[[]json.RawMessage](raw); a != nil {
					kind = "nonempty"
				} else if raw[0] == '{' {
					kind = "object"
				} else if raw[0] == '"' {
					kind = "string"
				} else {
					kind = "number"
				}
			}
			out += key + "=" + kind + " "
		}
		return out + fmt.Sprintf("extra=%d", other)
	}
	return describe(d) + " page(" + describe(value[object](d["pageInfo"])) + ")"
}

// Preserve the reservation's canonical JSON shape. Populate the observation
// from the returned membership and bytes rather than the intended mutation.
type entry struct {
	Folder          bool
	Target, Payload string
}

func (p probe) tree(ctx context.Context, base string, count int) ([32]byte, error) {
	observed := make([]entry, 0, count)
	dirs := []string{"/", p.Root, p.Root + "/check"}
	names := []string{path.Base(p.Root), "check", "original"}
	for i, dir := range dirs {
		listing := "/files/list?path=" + url.QueryEscape(dir)
		members, err := p.read(ctx, "list", base+listing)
		if err != nil {
			return zero, err
		}
		if count == i {
			if !empty(members, false) {
				return zero, errors.New("nonempty")
			}
			break
		}
		rows := value[[]object](members["files"])
		if i == 1 && p.libraryRoot {
			if len(rows) != 3 {
				return zero, invalid
			}
			for j, item := range rows {
				if eq(item["name"], "library23") && eq(item["type"], "dir") && bound(item, p.Root+"/library23") {
					rows = append(rows[:j], rows[j+1:]...)
					break
				}
			}
		}
		if i == 1 && p.session != nil && p.session.Step > 0 {
			if len(rows) != 2 {
				return zero, errors.New("lab-directory")
			}
			if eq(rows[0]["name"], "native22") {
				rows[0], rows[1] = rows[1], rows[0]
			}
			if !eq(rows[1]["name"], "native22") || !eq(rows[1]["type"], "dir") || !bound(rows[1], p.Root+"/native22") {
				return zero, invalid
			}
			rows = rows[:1]
		}
		if i == 2 && p.marker != nil {
			rows, err = p.observeMarker(ctx, base, rows)
			if err != nil {
				return zero, err
			}
		}
		if len(members) != 1 || len(rows) != 1 || !eq(rows[0]["name"], names[i]) {
			return zero, errors.New("membership")
		}
		row := rows[0]
		target := path.Join(dir, value[string](row["name"]))
		if !bound(row, target) {
			return zero, errors.New("member-path")
		}
		if i < 2 {
			if !eq(row["type"], "dir") {
				return zero, errors.New("directory")
			}
			observed = append(observed, entry{true, target, ""})
			continue
		}
		modified := value[int64](row["modified"])
		expected := "fixture-a"
		if p.replaced {
			expected = "fixture-b"
		}
		if p.scheduled {
			expected = "fixture-c"
		}
		same := func(f object) bool {
			return bound(f, target) && eq(f["type"], "file") && eq(f["name"], "original") &&
				eq(f["size"], 9) && eq(f["hash"], fmt.Sprintf("%x", md5.Sum([]byte(expected)))) &&
				modified > 0 && modified <= 253402300799999 && eq(f["modified"], modified)
		}
		if !same(row) {
			return zero, errors.New("original-version")
		}
		query := url.QueryEscape(target)
		if p.auditSince > 0 {
			// Separate metadata-only post-removal evidence. Never construct a
			// content inventory here or pass it to a mutation gate.
			if p.marker == nil || p.marker.State != 2 || !p.scheduled {
				return zero, invalid
			}
			if _, err := p.get(ctx, "removed-marker", base+"/files/info?path="+url.QueryEscape(p.Root+"/check/marker"), false); err != nil {
				return zero, err
			}
			info, err := p.read(ctx, "retained-info", base+"/files/info?path="+query)
			if err != nil {
				return zero, err
			}
			after, err := p.read(ctx, "retained-parent", base+listing)
			if err != nil {
				return zero, err
			}
			members := value[[]object](after["files"])
			if !same(info) || len(after) != 1 || len(members) != 1 || !same(members[0]) {
				return zero, errors.New("retained-metadata")
			}
			p.marker.Current = modified
			return sha256.Sum256(after["files"]), nil
		}
		for j := 0; j < 2; j++ {
			info, err := p.read(ctx, "info", base+"/files/info?path="+query)
			if err != nil {
				return zero, err
			}
			if !same(info) {
				return zero, errors.New("info-version")
			}
			if j == 0 {
				b, err := p.get(ctx, "original", "/content"+base+"/files/get?path="+query, true)
				if err != nil {
					return zero, err
				}
				if string(b) != expected {
					return zero, errors.New("original-bytes")
				}
				observed = append(observed, entry{false, target, string(b)})
			}
		}
		after, err := p.read(ctx, "recheck", base+listing)
		if err != nil {
			return zero, err
		}
		membersAfter := value[[]object](after["files"])
		if p.marker != nil && p.marker.State == 1 {
			membersAfter, err = p.splitMarker(membersAfter)
			if err != nil {
				return zero, err
			}
		}
		if len(after) != 1 || len(membersAfter) != 1 || !same(membersAfter[0]) {
			return zero, errors.New("changed")
		}
		if p.modified != nil {
			*p.modified = modified
		}
	}
	b, _ := json.Marshal(observed)
	return sha256.Sum256(b), nil
}

// A missing path retains only request binding plus the checked parent.
// A present path must itself agree, including casing and encoding.
func bound(f object, target string) bool {
	for key, v := range f {
		if strings.EqualFold(key, "path") && (key != "path" || !eq(v, target)) {
			return false
		}
	}
	return true
}
