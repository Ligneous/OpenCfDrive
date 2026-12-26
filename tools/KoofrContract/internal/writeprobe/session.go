package writeprobe

import (
	"bytes"
	"context"
	"crypto/md5"
	"errors"
	"fmt"
	"net/url"
	"strings"
	"time"
)

// The disposable library has a closed vocabulary. No caller-provided path,
// payload, account discovery or content URL is accepted.
type Sample struct{ Name, Text string }

func Library(step int) []Sample {
	if step < 1 || step > 9 {
		return nil
	}
	a := []Sample{{"original", strings.Repeat("x", 65536)}, {"empty", ""}, {"résumé.txt", "example"}, {"note.txt", "first-sync"}, {"arrival.txt", "cloud-created"}}
	if step >= 6 {
		a[3].Text = "second-sync"
	}
	if step >= 8 {
		a[0].Text = strings.Repeat("v", 98327)
	}
	if step >= 9 {
		a[3].Text = "cloud-conflict"
	}
	count := min(4, step-1)
	if step >= 7 {
		count = 5
	}
	return a[:count]
}

type Inventory struct {
	Step     int
	Times    [5]int64
	Retained int64
	Trash    [32]byte
	At       int64
	Payload  []byte
	expected []byte
}

func (s Sample) MD5() string { return fmt.Sprintf("%x", md5.Sum([]byte(s.Text))) }
func (s Sample) match(row object, dir string, ms int64) bool {
	return ms >= 1000000000000 && ms <= time.Now().Add(time.Minute).UnixMilli() &&
		bound(row, dir+"/"+s.Name) && eq(row["type"], "file") && eq(row["name"], s.Name) &&
		eq(row["size"], len(s.Text)) && eq(row["hash"], s.MD5()) && eq(row["modified"], ms)
}

func InspectSession(ctx context.Context, c Config, prior Evidence, since int64, step, read int) (Inventory, error) {
	var view Inventory
	if step < 0 || step > 9 || since <= 0 || prior.Account == zero || prior.Mount == "" || read < -1 || read >= len(Library(step)) {
		return view, invalid
	}
	view.Step = step
	c.session = &view
	c.marker = &Deletion{State: 2}
	c.scheduled = true
	c.auditSince = since
	p := endpoint(c)
	e, err := p.inspect(ctx, prior.Account, prior.Mount, 3)
	if err != nil {
		return Inventory{}, err
	}
	if e.Recovery != prior.Recovery || c.marker.Current <= 0 || c.marker.Trash == zero {
		return Inventory{}, errors.New("recovery")
	}
	view.Retained = c.marker.Current
	view.Trash = c.marker.Trash
	view.At = e.At
	if step > 0 {
		if err = p.catalog(ctx, prior.Mount, read); err != nil {
			return Inventory{}, err
		}
	}
	return view, nil
}

func (p probe) catalog(ctx context.Context, mount string, read int) error {
	v := p.session
	base := "/api/v2/mounts/" + mount + "/files/"
	dir := p.Root + "/native22"
	items := Library(v.Step)
	for pass := 0; pass < 2; pass++ {
		listing, e := p.read(ctx, "catalog", base+"list?path="+url.QueryEscape(dir))
		if e != nil {
			return e
		}
		rows := value[[]object](listing["files"])
		if len(listing) != 1 || rows == nil || len(rows) != len(items) {
			return errors.New("unexpected-members")
		}
		for i, item := range items {
			var found object
			for _, f := range rows {
				if eq(f["name"], item.Name) {
					if found != nil {
						return invalid
					}
					found = f
				}
			}
			ms := value[int64](found["modified"])
			if !item.match(found, dir, ms) || pass == 1 && v.Times[i] != ms {
				return fmt.Errorf("list-evidence-%d", i)
			}
			if pass == 1 {
				continue
			}
			v.Times[i] = ms
			q := "?path=" + url.QueryEscape(dir+"/"+item.Name)
			info, e := p.read(ctx, "session-info", base+"info"+q)
			if e != nil {
				return e
			}
			if !item.match(info, dir, ms) {
				return fmt.Errorf("info-evidence-%d", i)
			}
			if i == read {
				v.expected = []byte(item.Text)
				payload, e := p.get(ctx, "session-content", "/content"+base+"get"+q, true)
				if e != nil {
					return e
				}
				if !bytes.Equal(payload, v.expected) {
					return errors.New("readback")
				}
				v.Payload = payload
				v.expected = nil
				after, e := p.read(ctx, "verify-info", base+"info"+q)
				if e != nil {
					return e
				}
				if !item.match(after, dir, ms) {
					return errors.New("version-changed")
				}
			}
		}
	}
	return nil
}
