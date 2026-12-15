package strict

import (
	"bytes"
	"encoding/json"
	"strings"
	"unicode/utf8"
)

// Reject duplicate fields before the SDK can silently merge values.
func UniqueJSON(b []byte) bool {
	if !utf8.Valid(b) || !json.Valid(b) {
		return false
	}
	d := json.NewDecoder(bytes.NewReader(b))
	d.UseNumber()
	var visit func(int) bool
	visit = func(depth int) bool {
		if depth > 32 {
			return false
		}
		v, e := d.Token()
		if e != nil {
			return false
		}
		if v != json.Delim('{') && v != json.Delim('[') {
			return true
		}
		seen := map[string]bool{}
		for d.More() {
			if v == json.Delim('{') {
				key, e := d.Token()
				name, ok := key.(string)
				name = strings.ToUpper(name)
				if e != nil || !ok || seen[name] {
					return false
				}
				seen[name] = true
			}
			if !visit(depth + 1) {
				return false
			}
		}
		_, e = d.Token()
		return e == nil
	}
	return visit(0)
}
