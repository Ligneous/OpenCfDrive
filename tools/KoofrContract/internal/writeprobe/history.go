//go:build writelab

package writeprobe

import (
	"context"
	"crypto/md5"
	"crypto/sha256"
	"errors"
	"fmt"
	"net/url"
	"regexp"
)

var safeRevision = regexp.MustCompile("^[A-Za-z0-9_-]{1,128}$")

// Require a full observation of the scheduled edit before querying its
// two predecessors. Treat version references as opaque and path scoped.
func History(ctx context.Context, c Config, account [32]byte, mount string) (Evidence, int64, [32]byte, error) {
	c.scheduled = true
	return endpoint(c).history(ctx, account, mount)
}

func (p probe) history(ctx context.Context, account [32]byte, mount string) (Evidence, int64, [32]byte, error) {
	var ms int64
	var none Evidence
	p.modified = &ms
	if account == zero || mount == "" || !p.scheduled {
		return none, 0, zero, invalid
	}
	e, err := p.inspect(ctx, account, mount, 3)
	if err != nil {
		return none, 0, zero, err
	}
	file := p.Root + "/check/original"
	base := "/api/v2.1/mounts/" + mount + "/files/"
	query := "?path=" + url.QueryEscape(file)
	listing := base + "versions" + query
	v, err := p.read(ctx, "versions", listing)
	if err != nil {
		return none, 0, zero, err
	}
	versions := value[[]object](v["versions"])
	if len(v) != 1 || len(versions) != 2 {
		return none, 0, zero, fmt.Errorf("version-count=%d fields=%d", len(versions), len(v))
	}
	seen := map[string]bool{}
	var prior int64
	for i, row := range versions {
		id := value[string](row["id"])
		tm := value[int64](row["modified"])
		if !safeRevision.MatchString(id) || seen[id] || tm <= prior || tm >= ms || !eq(row["size"], 9) || !bound(row, file) ||
			row["name"] != nil && !eq(row["name"], "original") || row["type"] != nil && !eq(row["type"], "file") {
			return none, 0, zero, fmt.Errorf("version-row id_ok=%t chronological=%t size_ok=%t path_ok=%t type_ok=%t", safeRevision.MatchString(id), tm > prior && tm < ms, eq(row["size"], 9), bound(row, file), row["type"] == nil || eq(row["type"], "file"))
		}
		seen[id] = true
		prior = tm
		expected := []string{"fixture-a", "fixture-b"}[i]
		if row["hash"] != nil && !eq(row["hash"], fmt.Sprintf("%x", md5.Sum([]byte(expected)))) {
			return none, 0, zero, errors.New("version-hash")
		}
	}
	for i, row := range versions {
		id := value[string](row["id"])
		expected := []string{"fixture-a", "fixture-b"}[i]
		body, err := p.get(ctx, "revision", "/content"+base+"get"+query+"&version="+url.QueryEscape(id), true)
		if err != nil {
			return none, 0, zero, err
		}
		if string(body) != expected {
			kind := "unknown"
			switch string(body) {
			case "fixture-a", "fixture-b":
				kind = "other-prior"
			case "fixture-c":
				kind = "current"
			}
			return none, 0, zero, fmt.Errorf("revision-content row=%d matches=%s supplied_hash=%t", i, kind, row["hash"] != nil)
		}
	}
	again, err := p.read(ctx, "versions-repeat", listing)
	if err != nil {
		return none, 0, zero, err
	}
	if len(again) != 1 || string(v["versions"]) != string(again["versions"]) {
		return none, 0, zero, errors.New("history-changed")
	}
	f, err := p.read(ctx, "current", "/api/v2/mounts/"+mount+"/files/info"+query)
	if err != nil {
		return none, 0, zero, err
	}
	if !bound(f, file) || !eq(f["name"], "original") || !eq(f["type"], "file") || !eq(f["modified"], ms) || !eq(f["size"], 9) ||
		!eq(f["hash"], fmt.Sprintf("%x", md5.Sum([]byte("fixture-c")))) {
		return none, 0, zero, errors.New("revision-head")
	}
	return e, ms, sha256.Sum256(v["versions"]), nil
}
