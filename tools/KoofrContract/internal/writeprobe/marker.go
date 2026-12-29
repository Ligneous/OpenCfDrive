package writeprobe

import (
	"context"
	"crypto/md5"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"net/url"
	"time"
)

// Only the disposable marker can change. All original checks still apply.
type Deletion struct {
	State          int
	Stamp, Current int64
	Trash          [32]byte
}

func ObserveMarker(ctx context.Context, c Config, a [32]byte, m string, state int) (Evidence, Deletion, error) {
	var d Deletion
	if state < 0 || state > 2 {
		return Evidence{}, d, invalid
	}
	d.State = state
	c.marker = &d
	e, current, err := ObserveEdit(ctx, c, a, m, true)
	d.Current = current
	return e, d, err
}

var markerDenied = errors.New("marker evidence missing")

func RemovalAudit(ctx context.Context, c Config, a [32]byte, m string, since int64) (Evidence, Deletion, error) {
	d := Deletion{State: 2}
	if since <= 0 || since > time.Now().Unix() || a == zero || m == "" {
		return Evidence{}, Deletion{}, invalid
	}
	c.marker = &d
	c.scheduled = true
	c.auditSince = since
	e, err := endpoint(c).inspect(ctx, a, m, 3)
	return e, d, err
}

func (p probe) matchMarker(f object) bool {
	return eq(f["name"], "marker") && eq(f["type"], "file") && eq(f["size"], 9) &&
		eq(f["hash"], fmt.Sprintf("%x", md5.Sum([]byte("discard-1")))) && bound(f, p.Root+"/check/marker") &&
		p.marker.Stamp > 0 && p.marker.Stamp <= 253402300799999 && eq(f["modified"], p.marker.Stamp)
}

func (p probe) splitMarker(rows []object) ([]object, error) {
	if len(rows) != 2 {
		return nil, markerDenied
	}
	if eq(rows[1]["name"], "marker") {
		rows[0], rows[1] = rows[1], rows[0]
	}
	if !p.matchMarker(rows[0]) || !eq(rows[1]["name"], "original") {
		return nil, markerDenied
	}
	return rows[1:], nil
}

func (p probe) observeMarker(ctx context.Context, base string, rows []object) ([]object, error) {
	if p.marker.State != 1 {
		return rows, nil
	}
	for _, r := range rows {
		if eq(r["name"], "marker") {
			p.marker.Stamp = value[int64](r["modified"])
		}
	}
	rest, err := p.splitMarker(rows)
	if err != nil {
		return nil, err
	}
	query := "?path=" + url.QueryEscape(p.Root+"/check/marker")
	for i := 0; i < 2; i++ {
		f, err := p.read(ctx, "marker-info", base+"/files/info"+query)
		if err != nil {
			return nil, err
		}
		if !p.matchMarker(f) {
			return nil, markerDenied
		}
		if i == 0 {
			b, err := p.get(ctx, "marker-content", "/content"+base+"/files/get"+query, true)
			if err != nil {
				return nil, err
			}
			if string(b) != "discard-1" {
				return nil, markerDenied
			}
		}
	}
	return rest, nil
}

func (p probe) trashKinds(d object, m string) string {
	rows := value[[]object](d["files"])
	if len(rows) != 1 {
		return "wrong-count"
	}
	f := rows[0]
	return fmt.Sprintf("mount=%t name=%t path=%t type=%t type_present=%t size=%t deleted=%t hash_present=%t", eq(f["mountId"], m), eq(f["name"], "marker"), eq(f["path"], p.Root+"/check/marker"), eq(f["type"], "file"), f["type"] != nil, eq(f["size"], 9), value[int64](f["deleted"]) > 0, f["hash"] != nil)
}

func (p probe) checkTrash(d object, m string) bool {
	rows := value[[]object](d["files"])
	mounts := value[object](d["mounts"])
	page := value[object](d["pageInfo"])
	if len(rows) == len(p.Retired) {
		return p.afterMarkerRetention(d, m, time.Now().Unix())
	}
	if len(d) != 4 || len(rows) != 1+len(p.Retired) || len(mounts) != 1 || mounts[m] == nil || page == nil || !(len(page) == 0 || len(page) == 1 && string(page["cursor"]) == "null") ||
		value[int64](d["retentionDays"]) <= 0 {
		return false
	}
	f, valid := retainedMarker(rows, p.Root, m, p.Retired)
	if !valid {
		return false
	}
	typed := eq(f["type"], "file")
	if p.auditSince > 0 {
		// Tombstones can omit type. Do not infer a recoverable file from
		// this record. Require the dispatch window and independent 404.
		when := value[int64](f["deleted"])
		if when < 1_000_000_000_000 {
			when *= 1000
		}
		if when < p.auditSince*1000 || when > (p.auditSince+60)*1000 || f["isDir"] != nil && !eq(f["isDir"], false) {
			return false
		}
		typed = typed || f["type"] == nil
	}
	if !eq(f["mountId"], m) || !eq(f["name"], "marker") || !eq(f["path"], p.Root+"/check/marker") || !typed ||
		!eq(f["size"], 9) || value[int64](f["deleted"]) <= 0 || f["hash"] != nil && !eq(f["hash"], fmt.Sprintf("%x", md5.Sum([]byte("discard-1")))) {
		return false
	}
	b, _ := json.Marshal(f)
	p.marker.Trash = sha256.Sum256(b)
	return true
}
