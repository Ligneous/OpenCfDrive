package writeprobe

import (
	"context"
	"crypto/md5"
	"fmt"
	"io"
	"net/http"
	"strings"
	"testing"
)

type removalTransport func(*http.Request) (*http.Response, error)

func (f removalTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestScopedAbsence(t *testing.T) {
	for _, fault := range []string{"", "existing", "denied", "redirect", "directory", "null", "old", "extra", "other", "changed", "ambiguous"} {
		t.Run("absence-"+fault, func(t *testing.T) {
			c := candidate()
			c.marker = &Deletion{State: 2}
			c.scheduled = true
			c.auditSince = 1700000000
			steps := replies(3)
			for i := range steps {
				steps[i].body = strings.ReplaceAll(steps[i].body, fmt.Sprintf("%x", md5.Sum([]byte("fixture-a"))), fmt.Sprintf("%x", md5.Sum([]byte("fixture-c"))))
			}
			steps[4].body = `{"files":[{"mountId":"lab","path":"` + lab + `/check/marker","name":"marker","size":9,"deleted":1700000010000}],"pageInfo":{},"mounts":{"lab":{}},"retentionDays":1}`
			steps[8] = reply{strings.Replace(info, "original", "marker", 1), "{}"}
			steps = append(steps[:9:9], steps[10:]...)
			code := 404
			switch fault {
			case "existing":
				code = 200
			case "denied":
				code = 403
			case "redirect":
				code = 302
			case "directory":
				steps[4].body = strings.Replace(steps[4].body, "\"deleted\"", "\"type\":\"dir\",\"deleted\"", 1)
			case "null":
				steps[4].body = strings.Replace(steps[4].body, "\"deleted\"", "\"type\":null,\"deleted\"", 1)
			case "old":
				steps[4].body = strings.Replace(steps[4].body, "170000001", "160000001", 1)
			case "extra":
				steps[4].body = strings.Replace(steps[4].body, "[{", "[{},{", 1)
			case "other":
				steps[4].body = strings.Replace(steps[4].body, "lab", "other", 1)
			case "changed":
				steps[9].body = "{}"
			case "ambiguous":
				steps[10].body = emptyList
			}
			calls, reserved, recorded := 0, 0, 0
			c.Reserve = func(n int64) error {
				reserved++
				if n != 16384 {
					t.Fatal("unexpected content")
				}
				return nil
			}
			c.Record = func(int64) error { recorded++; return nil }
			tr := removalTransport(func(r *http.Request) (*http.Response, error) {
				if calls >= 11 || r.Method != "GET" || r.URL.RequestURI() != steps[calls].route || r.URL.Host != "app.koofr.net" {
					t.Fatal("scope")
				}
				data := steps[calls].body
				status := 200
				if calls == 8 {
					status = code
				}
				calls++
				return &http.Response{StatusCode: status, ContentLength: int64(len(data)), Body: io.NopCloser(strings.NewReader(data)), Header: http.Header{"Content-Type": {"application/json"}}}, nil
			})
			p := probe{c, "https://app.koofr.net", tr}
			e, err := p.inspect(context.Background(), expected, "lab", 3)
			if (err == nil) != (fault == "") || err == nil && (calls != 11 || reserved != 11 || recorded != 11 || p.marker.Trash == zero || p.marker.Current != 1700000000000 || e.Tree == zero) {
				t.Fatal("wrong acceptance")
			}
		})
	}
}
