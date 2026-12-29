//go:build writelab

package writeprobe

import (
	"context"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"path"
	"regexp"
	"time"
)

// A deletion observation is a time-bound reference, not a promise that the
// trash body is still recoverable. Keep the original independent marker.
type Retirement struct {
	ID       string
	Before   Member
	Dispatch int64
	Deleted  int64
}

var operationID = regexp.MustCompile("^[0-9a-f]{32}$")

func retainedMarker(rows []object, root, mount string, records []Retirement) (object, bool) {
	if len(rows) != len(records)+1 || len(rows) > 100 {
		return nil, false
	}
	return matchRetirements(rows, root, mount, records)
}

// The signed historical dispatch window and original recovery policy are
// checked by LibraryAnchor and ConnectLibrary. Absence past retention is
// compatible with expiry. It cannot confirm a new removal or prove its cause.
func (p probe) afterMarkerRetention(d object, mount string, now int64) bool {
	days := value[int64](d["retentionDays"])
	if !p.libraryRoot || !p.scheduled || p.agedMarker == nil || p.auditSince <= 0 ||
		days < 7 || days > 3650 || now-86400*days-60 < p.auditSince ||
		*p.agedMarker != 0 && *p.agedMarker != days || len(d) != 4 {
		return false
	}
	rows := value[[]object](d["files"])
	page := value[object](d["pageInfo"])
	mounts := value[object](d["mounts"])
	if rows == nil || len(rows) != len(p.Retired) || len(rows) > 99 || page == nil ||
		!(len(page) == 0 || len(page) == 1 && string(page["cursor"]) == "null") ||
		mounts == nil || len(rows) == 0 && len(mounts) != 0 ||
		len(rows) > 0 && (len(mounts) != 1 || mounts[mount] == nil) {
		return false
	}
	if _, ok := matchRetirements(rows, p.Root, mount, p.Retired); !ok {
		return false
	}
	*p.agedMarker = days
	return true
}

func matchRetirements(rows []object, root, mount string, records []Retirement) (object, bool) {
	taken := make([]bool, len(rows))
	seen := map[string]bool{}
	for k, rec := range records {
		m := rec.Before
		if !operationID.MatchString(rec.ID) || seen[rec.ID] || !SafeRelative(m.Path) || m.Dir || m.Size < 0 || m.Modified <= 0 || rec.Dispatch <= 0 {
			return nil, false
		}
		seen[rec.ID] = true
		found := -1
		var when int64
		for i, row := range rows {
			if taken[i] || !eq(row["mountId"], mount) || !eq(row["path"], root+"/library23/"+m.Path) ||
				!eq(row["name"], path.Base(m.Path)) || !eq(row["size"], m.Size) ||
				row["type"] != nil && !eq(row["type"], "file") || row["isDir"] != nil && !eq(row["isDir"], false) ||
				row["hash"] != nil && !eq(row["hash"], m.MD5) {
				continue
			}
			stamp := value[int64](row["deleted"])
			if stamp < 1_000_000_000_000 {
				stamp *= 1000
			}
			if stamp < rec.Dispatch*1000 || stamp > (rec.Dispatch+60)*1000 || rec.Deleted != 0 && rec.Deleted != stamp {
				continue
			}
			if found != -1 {
				return nil, false
			}
			found, when = i, stamp
		}
		if found < 0 {
			return nil, false
		}
		taken[found] = true
		records[k].Deleted = when
	}
	for i, row := range rows {
		if !taken[i] {
			return row, true
		}
	}
	return nil, len(rows) == len(records)
}

// The only caller supplies a pre-reserved, independently backed up version.
// No retry or unconditional form. A stale probe may never authorize deletion.
func (w *Workspace) ConditionalRemove(ctx context.Context, m Member) (int, error) {
	if !SafeRelative(m.Path) || m.Dir || m.Modified <= 0 || m.Size <= 0 || len(m.MD5) != 32 || len(m.SHA256) != 64 {
		return 0, invalid
	}
	q := url.Values{"path": {w.rootPath + "/" + m.Path}, "removeIfHash": {m.MD5}, "removeIfSize": {fmt.Sprint(m.Size)}, "removeIfModified": {fmt.Sprint(m.Modified)}}
	route := w.base + "remove?" + q.Encode()
	request, e := http.NewRequestWithContext(ctx, http.MethodDelete, w.p.origin+route, nil)
	if e != nil || request.URL.RequestURI() != route || ctx.Err() != nil {
		return 0, invalid
	}
	request.Header.Set("User-Agent", "go koofrclient")
	request.Header.Set("Accept-Encoding", "identity")
	request.SetBasicAuth(w.p.Email, w.p.Password)
	if w.p.Reserve(16384) != nil {
		return 0, invalid
	}
	res, e := w.p.transport.RoundTrip(request)
	if e != nil {
		return 0, errors.New("remove-transport")
	}
	defer res.Body.Close()
	body, e := io.ReadAll(io.LimitReader(res.Body, 16384))
	if w.p.Record(int64(len(body))) != nil {
		return res.StatusCode, errors.New("remove-accounting")
	}
	if e != nil || ctx.Err() != nil || len(body) >= 16384 || res.Uncompressed || len(res.Trailer) > 0 || res.ContentLength >= 0 && res.ContentLength != int64(len(body)) {
		return res.StatusCode, errors.New("remove-body")
	}
	for _, name := range []string{"Content-Encoding", "Content-Range", "Location", "Link", "Trailer"} {
		if len(res.Header.Values(name)) > 0 {
			return res.StatusCode, errors.New("remove-headers")
		}
	}
	switch res.StatusCode {
	case 409, 412:
		return res.StatusCode, nil
	case 200, 204:
		if len(body) == 0 || string(body) == "{}" {
			return res.StatusCode, nil
		}
	}
	// Preserve only the numeric status. A non-contract response cannot
	// establish a refusal or successful removal.
	return res.StatusCode, errors.New("remove-response")
}

func (w *Workspace) ConfirmRemoval(ctx context.Context, rec Retirement, history []Retirement) error {
	if !SafeRelative(rec.Before.Path) || rec.Dispatch <= 0 || rec.Dispatch > time.Now().Unix() || len(history) == 0 ||
		history[len(history)-1] != rec {
		return invalid
	}
	if _, e := w.p.get(ctx, "removed-library", w.base+"info?path="+url.QueryEscape(w.rootPath+"/"+rec.Before.Path), false); e != nil {
		return e
	}
	recycle, e := w.p.read(ctx, "library-trash", "/api/v2.1/trash?pageSize=1000")
	p := w.p
	p.Retired = history
	if e != nil || !p.checkTrash(recycle, w.mount) || history[len(history)-1].Deleted <= 0 {
		return errors.New("remove-trash")
	}
	return nil
}
