package main

import (
	"bytes"
	"encoding/json"
	"strings"
	"testing"

	"example.org/koofrcontract/internal/catalog"
)

func TestRedactionAndFailureReasons(t *testing.T) {
	parent := "/private-neighbor"
	for _, e := range catalog.Sample().Files[:2] {
		path := parent + "/" + e.Name
		b, _ := json.Marshal(e)
		row := parse(b)
		for _, tc := range []struct{ key, raw, kind, reason string }{
			{"path", "", "missing", "missing"},
			{"path", "null", "null", "null"},
			{"path", `""`, "string", "empty"},
			{"path", `"` + e.Name + `"`, "string", "basename-only"},
			{"path", `"` + path[1:] + `"`, "string", "form"},
			{"path", `"/neighbor"`, "string", "value"},
			{"name", `"private-neighbor\\nforged"`, "string", "value"},
			{"type", `{"private-neighbor":0}`, "object", "wrong-type"},
			{"size", "[]", "array", "wrong-type"},
			{"size", "false", "boolean", "wrong-type"},
			{"size", "-1", "number", "out-of-range"},
			{"hash", `"bad"`, "string", "length"},
			{"hash", `"` + strings.Repeat("z", 32) + `"`, "string", "format"},
			{"hash", `"` + strings.ToUpper(e.Hash) + `"`, "string", "letter-case"},
			{"hash", `"` + strings.Repeat("0", 32) + `"`, "string", "value"},
			{"modified", `"0"`, "string", "wrong-type"},
			{"modified", "1700000000", "number", "seconds-form"},
			{"modified", "1700000000000", "number", "rounded-second"},
			{"modified", "1700000000123.1", "number", "non-integer-form"},
			{"modified", "253402300800000", "number", "out-of-range"},
			{"modified", "1700000000999", "number", "value"},
		} {
			f := parse(b)
			f["path"], _ = json.Marshal(path)
			f[tc.key] = json.RawMessage(tc.raw)
			if eq(f, "path", path) && match(f, e) {
				t.Fatal("strict predicate accepted a mismatch")
			}
			var buf bytes.Buffer
			explain(&buf, f, row, path, e)
			report := buf.String()
			if strings.Count(report, "\n") != 6 || strings.Contains(report, "private-neighbor") || strings.Contains(report, e.Hash) ||
				!strings.Contains(report, "field="+tc.key+" json="+tc.kind+" ") ||
				!strings.Contains(report, "check="+tc.reason+"\n") || strings.Count(report, "check=match\n") != 5 {
				t.Fatalf("unexpected reason %s %s", tc.key, tc.reason)
			}
		}
	}
}
