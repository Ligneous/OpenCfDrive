package writeprobe

import (
	"context"
	"crypto/md5"
	"crypto/sha256"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync/atomic"
	"testing"
)

const lab = "/ocfd-lab-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
const base = "/api/v2/mounts/lab"
const encoded = "%2Focfd-lab-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
const membership = base + "/files/list?path="
const info = base + "/files/info?path=" + encoded + "%2Fcheck%2Foriginal"
const content = "/content" + base + "/files/get?path=" + encoded + "%2Fcheck%2Foriginal"
const markerContent = "/content" + base + "/files/get?path=" + encoded + "%2Fcheck%2Fmarker"
const mount = `{"id":"lab","type":"device","origin":"hosted","online":true,"isPrimary":true,"isShared":false,"owner":{"email":"lab@example.invalid","id":"new"},"users":[{"id":"new"}],"groups":[],"permissions":{"OWNER":true,"READ":true,"WRITE":true},"canUpload":true,"canWrite":true,"spaceUsed":0,"spaceTotal":256,"overQuota":false,"almostOverQuota":false}`
const emptyList = `{"files":[]}`

var expected = sha256.Sum256([]byte("new"))

type reply struct{ route, body string }

func replies(count int) []reply {
	all := []reply{
		{"/api/v2/user", `{"id":"new","email":"lab@example.invalid"}`},
		{"/api/v2/mounts", `{"mounts":[` + mount + `]}`},
		{base, mount},
		{"/api/v2/shared", emptyList},
		{"/api/v2.1/trash?pageSize=1000", `{"files":[],"pageInfo":{"cursor":null}}`},
		{membership + "%2F", emptyList},
	}
	if count > 0 {
		all[5].body = `{"files":[{"type":"dir","name":"` + lab[1:] + `"}]}`
		all = append(all, reply{membership + encoded, emptyList})
	}
	if count > 1 {
		all[6].body = `{"files":[{"type":"dir","name":"check"}]}`
		all = append(all, reply{membership + encoded + "%2Fcheck", emptyList})
	}
	if count > 2 {
		file := fmt.Sprintf(`{"name":"original","type":"file","modified":1700000000000,"size":9,"hash":"%x"}`, md5.Sum([]byte("fixture-a")))
		all[7].body = `{"files":[` + file + `]}`
		all = append(all, reply{info, file}, reply{content, "fixture-a"}, reply{info, file}, all[7])
	}
	return all
}

func candidate() Config {
	return Config{Email: "lab@example.invalid", Password: "synthetic", Root: lab, ProtectedAccount: sha256.Sum256([]byte("excluded")), ProtectedMount: "forbidden"}
}

func simulate(t *testing.T, c Config, count int, account [32]byte, pin string, responses []reply, accepted bool, expectedCalls int) {
	t.Helper()
	var calls atomic.Int32
	server := httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		i := int(calls.Add(1)) - 1
		u, p, ok := r.BasicAuth()
		if !ok || u != "lab@example.invalid" || p != "synthetic" || r.Method != "GET" || r.ContentLength != 0 || i >= len(responses) ||
			r.RequestURI != responses[i].route || r.Header.Get("Accept-Encoding") != "identity" || r.Header.Get("Range") != "" {
			t.Error("unexpected request")
			w.WriteHeader(400)
			return
		}
		if r.RequestURI != content && r.RequestURI != markerContent {
			w.Header().Set("Content-Type", "application/json")
		} else {
			w.Header().Set("Content-Type", "application/octet-stream")
		}
		switch responses[i].body {
		case "redirect":
			http.Redirect(w, r, "/unapproved", 302)
		case "denied":
			w.WriteHeader(403)
		default:
			io.WriteString(w, responses[i].body)
		}
	}))
	defer server.Close()
	var reserved, recorded int64
	if c.Reserve == nil {
		c.Reserve = func(n int64) error { reserved += n; return nil }
	}
	if c.Record == nil {
		c.Record = func(n int64) error { recorded += n; return nil }
	}
	p := probe{c, server.URL, server.Client().Transport}
	e, err := p.inspect(context.Background(), account, pin, count)
	if n := int(calls.Load()); n != expectedCalls {
		t.Fatalf("requests got %d want %d: %v", n, expectedCalls, err)
	}
	if !accepted {
		if err == nil || e != (Evidence{}) || strings.Contains(err.Error(), "synthetic") || strings.Contains(err.Error(), "private") {
			t.Fatal("failure boundary")
		}
		return
	}
	if err != nil || e.Account != expected || e.Mount != "lab" || e.Recovery == zero || e.At <= 0 {
		t.Fatalf("evidence: %v", err)
	}
	var wantReserved, wantRecorded int64
	for _, r := range responses {
		if r.route == content || r.route == markerContent {
			wantReserved += 10
		} else {
			wantReserved += 16384
		}
		wantRecorded += int64(len(r.body))
	}
	if reserved != wantReserved || recorded != wantRecorded {
		t.Fatal("accounting")
	}
	items := []string{
		`{"Folder":true,"Target":"` + lab + `","Payload":""}`,
		`{"Folder":true,"Target":"` + lab + `/check","Payload":""}`,
		`{"Folder":false,"Target":"` + lab + `/check/original","Payload":"fixture-a"}`,
	}
	if c.scheduled {
		items[2] = strings.Replace(items[2], "fixture-a", "fixture-c", 1)
	}
	if e.Tree != sha256.Sum256([]byte("["+strings.Join(items[:count], ",")+"]")) {
		t.Fatal("tree mismatch")
	}
}

func TestObserveAllBootstrapStates(t *testing.T) {
	simulate(t, candidate(), 0, zero, "", replies(0), true, 6)
	for n := 0; n <= 3; n++ {
		rs := replies(n)
		simulate(t, candidate(), n, expected, "lab", rs, true, len(rs))
	}
}

func TestUnboundAndUnavailable(t *testing.T) {
	for _, bad := range []string{lab + "/check", lab + "%2F", lab + "?", lab + "/..", ""} {
		c := candidate()
		c.Root = bad
		simulate(t, c, 0, zero, "", nil, false, 0)
	}
	simulate(t, candidate(), 3, zero, "", nil, false, 0)
	simulate(t, candidate(), 1, expected, "forbidden", nil, false, 0)
	simulate(t, candidate(), 1, expected, "lab%2F", nil, false, 0)
	simulate(t, candidate(), 1, sha256.Sum256([]byte("excluded")), "lab", nil, false, 0)
	c := candidate()
	c.Reserve = func(int64) error { return errors.New("private") }
	simulate(t, c, 0, zero, "", nil, false, 0)
	c = candidate()
	c.Record = func(int64) error { return errors.New("private") }
	simulate(t, c, 0, zero, "", replies(0), false, 1)
	if _, err := Observe(context.Background(), candidate(), zero, "", 0); err == nil {
		t.Fatal("discovery via observe")
	}
}

func TestRejectAtFirstAnomaly(t *testing.T) {
	for _, test := range []struct {
		name     string
		idx      int
		from, to string
	}{
		{"protected-account", 0, "new", "excluded"},
		{"wrong-user", 0, "new", "different"},
		{"wrong-email", 0, "lab@", "other@"},
		{"duplicate", 0, `"id"`, `"ID":"private","id"`},
		{"redirect", 0, "", "redirect"},
		{"auth", 0, "", "denied"},
		{"protected-mount", 1, "lab", "forbidden"},
		{"changed-mount", 1, "lab", "other"},
		{"third-party", 1, "hosted", "external"},
		{"second-mount", 1, mount, mount + ",{}"},
		{"shared", 2, `"isShared":false`, `"isShared":true`},
		{"shared-user", 2, `[{"id":"new"}]`, `[{"id":"new"},{}]`},
		{"shared-group", 2, `"groups":[]`, `"groups":[{}]`},
		{"non-owner", 2, `"OWNER":true`, `"OWNER":false`},
		{"owner-drift", 2, "new", "other"},
		{"write-revoked", 2, `"WRITE":true`, `"WRITE":false`},
		{"missing-usage", 2, `"spaceUsed":0`, `"spaceUsed":null`},
		{"usage", 2, `"spaceUsed":0`, `"spaceUsed":5`},
		{"quota", 2, "256", "30"},
		{"shared-files", 3, "[]", "[{}]"},
		{"null", 3, "[]", "null"},
		{"trash", 4, "[]", "[{}]"},
		{"next-page", 4, "null", `"private"`},
		{"extra", 5, `[{`, `[{}, {`},
		{"changed-check", 6, `"check"`, `"Check"`},
		{"wrong-path", 7, `"type"`, `"path":"/private","type"`},
		{"inconsistent-info", 8, `"size":9`, `"size":8`},
		{"bad-content", 9, "", "fixture-b"},
		{"short-content", 9, "", "fixture-"},
		{"overlong-content", 9, "", "fixture-a1"},
		{"missing-receipt", 10, "", "denied"},
		{"stale", 10, "1700000000000", "1700000010000"},
		{"omission", 11, "", emptyList},
	} {
		t.Run(test.name, func(t *testing.T) {
			rs := replies(3)
			if test.from == "" {
				rs[test.idx].body = test.to
			} else {
				rs[test.idx].body = strings.Replace(rs[test.idx].body, test.from, test.to, 1)
			}
			simulate(t, candidate(), 3, expected, "lab", rs, false, test.idx+1)
		})
	}
	simulate(t, candidate(), 0, zero, "", replies(1), false, 6)
	simulate(t, candidate(), 2, expected, "lab", replies(3), false, 8)
	simulate(t, candidate(), 0, zero, "", []reply{{"/api/v2/user", `{"id":"excluded","email":"lab@example.invalid"}`}}, false, 1)
}

func TestEmptyRecoveryInventory(t *testing.T) {
	const sample = `{"files":[],"pageInfo":{},"mounts":{},"retentionDays":7}`
	for _, tc := range []struct {
		from, to string
		want     bool
	}{
		{"7", "7", true}, {"7", "0", false}, {"7", "null", false}, {"7", `"7"`, false},
		{`"mounts":{}`, `"mounts":{"other":{}}`, false}, {`"pageInfo":{}`, `"pageInfo":{"cursor":"another"}`, false},
		{"[]", "[{}]", false}, {"7", `7,"extra":true`, false},
	} {
		rs := replies(0)
		rs[4].body = strings.Replace(sample, tc.from, tc.to, 1)
		n := 5
		if tc.want {
			n++
		}
		simulate(t, candidate(), 0, zero, "", rs, tc.want, n)
	}
}
