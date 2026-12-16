package main

import (
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"strconv"
	"strings"

	"example.org/koofrcontract/internal/catalog"
)

// Only emit a closed vocabulary, even for a malicious response. Compare the
// independent object path with the request and the optional list path separately.
func explain(out io.Writer, info, row fields, path string, member catalog.Entry) {
	for _, k := range []string{"path", "name", "type", "size", "hash", "modified"} {
		raw := info[k]
		kind, expected := jsonKind(raw), "string"
		if k == "modified" || k == "size" {
			expected = "number"
		}
		list := "unavailable"
		if jsonKind(row[k]) == expected {
			list = "different"
			if expected == "string" {
				var v string
				if json.Unmarshal(row[k], &v) == nil && eq(info, k, v) {
					list = "equal"
				}
			} else {
				var v int64
				if json.Unmarshal(row[k], &v) == nil && eq(info, k, v) {
					list = "equal"
				}
			}
		}
		reason := "wrong-type"
		switch kind {
		case "missing", "null":
			reason = kind
		case expected:
			reason = inspect(k, raw, path, member)
		}
		fmt.Fprintf(out, "field=%s json=%s type_ok=%t list=%s check=%s\n", k, kind, kind == expected, list, reason)
	}
}

func jsonKind(v json.RawMessage) string {
	if len(v) == 0 {
		return "missing"
	}
	switch v[0] {
	case 'n':
		return "null"
	case '"':
		return "string"
	case '[':
		return "array"
	case '{':
		return "object"
	case 't', 'f':
		return "boolean"
	}
	return "number"
}

func inspect(k string, data json.RawMessage, path string, member catalog.Entry) string {
	if k == "modified" || k == "size" {
		if strings.ContainsAny(string(data), ".eE") {
			return "non-integer-form"
		}
		n, err := strconv.ParseInt(string(data), 10, 64)
		if err != nil || n < 0 {
			return "out-of-range"
		}
		if k == "size" {
			if member.Size != nil && n == *member.Size {
				return "match"
			}
			return "value"
		}
		want := member.Modified
		switch {
		case n == want:
			return "match"
		case n == 0:
			return "out-of-range"
		case n == want/1000:
			return "seconds-form"
		case n > 253402300799999:
			return "out-of-range"
		case n%1000 == 0 && n/1000 == want/1000:
			return "rounded-second"
		default:
			return "value"
		}
	}
	var v string
	if json.Unmarshal(data, &v) != nil {
		return "wrong-type"
	}
	switch k {
	case "path":
		switch {
		case v == path:
			return "match"
		case v == "":
			return "empty"
		case v == member.Name:
			return "basename-only"
		case "/"+v == path || strings.ReplaceAll(v, "\\", "/") == path || strings.EqualFold(v, path):
			return "form"
		}
	case "hash":
		if len(v) != 32 {
			return "length"
		}
		if _, err := hex.DecodeString(v); err != nil {
			return "format"
		}
		if v == member.Hash {
			return "match"
		}
		if strings.EqualFold(v, member.Hash) {
			return "letter-case"
		}
	case "name":
		if v == member.Name {
			return "match"
		}
	case "type":
		if v == "file" {
			return "match"
		}
	}
	return "value"
}
