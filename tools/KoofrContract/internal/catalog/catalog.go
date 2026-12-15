// Package catalog describes only the fixed synthetic Phase A fixture.
package catalog

import (
	"bytes"
	"crypto/md5"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strings"

	"example.org/koofrcontract/internal/strict"
)

const Count = 1003
const Limit = 1 << 20

var Stop = errors.New("verification stopped")

type Entry struct {
	Name     string `json:"name"`
	Type     string `json:"type"`
	Size     *int64 `json:"size"`
	Hash     string `json:"hash"`
	Modified int64  `json:"modified"`
}
type Catalog struct {
	Files []Entry `json:"files"`
}

func Sample() Catalog {
	var c Catalog
	add := func(k, p string) {
		n := int64(len(p))
		c.Files = append(c.Files, Entry{k, "file", &n, fmt.Sprintf("%x", md5.Sum([]byte(p))), 1700000000123 + int64(len(c.Files))})
	}
	add("empty", "")
	add("original", "fixture-a")
	for i := 0; i < 1001; i++ {
		k := fmt.Sprintf("entry-%06d", i)
		add(k, k)
	}
	return c
}

// Do not pass through paths, owners, links or any other provider fields.
func Decode(b []byte, prefix string) (Catalog, error) {
	var c Catalog
	var doc map[string]json.RawMessage
	if len(b) > Limit || !strict.UniqueJSON(b) || json.Unmarshal(b, &doc) != nil || len(doc) != 1 || doc["files"] == nil ||
		json.Unmarshal(b, &c) != nil || len(c.Files) != Count {
		return Catalog{}, Stop
	}
	var source []struct{ Path *string }
	if json.Unmarshal(doc["files"], &source) != nil || len(source) != Count {
		return Catalog{}, Stop
	}
	expected := Sample().Index()
	for i := range c.Files {
		e := &c.Files[i]
		v, ok := expected[e.Name]
		if p := source[i].Path; p != nil && *p != "" && (prefix == "" || *p != prefix+"/"+e.Name) {
			return Catalog{}, Stop
		}
		if !ok || e.Type != "file" || e.Size == nil || *e.Size != *v.Size || !strings.EqualFold(e.Hash, v.Hash) ||
			e.Modified <= 0 || e.Modified > 253402300799999 {
			return Catalog{}, Stop
		}
		delete(expected, e.Name)
	}
	return c, nil
}
func Read(r io.Reader) (Catalog, error) {
	b, err := io.ReadAll(io.LimitReader(r, Limit+1))
	if err != nil || len(b) > Limit {
		return Catalog{}, Stop
	}
	return Decode(bytes.TrimSpace(b), "")
}
func (c Catalog) Index() map[string]Entry {
	m := map[string]Entry{}
	for _, e := range c.Files {
		m[e.Name] = e
	}
	return m
}
