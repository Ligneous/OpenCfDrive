//go:build writelab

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

type revisionTransport func(*http.Request) (*http.Response, error)

func (f revisionTransport) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestHistory(t *testing.T) {
	for _, fault := range []string{"", "id", "changed", "short", "wrong", "duplicate", "current", "foreign", "redirect"} {
		t.Run("history-"+fault, func(t *testing.T) {
			c := candidate()
			c.scheduled = true
			c.Record = func(int64) error { return nil }
			c.Reserve = c.Record
			steps := replies(3)
			for i := range steps {
				steps[i].body = strings.ReplaceAll(strings.ReplaceAll(steps[i].body, fmt.Sprintf("%x", md5.Sum([]byte("fixture-a"))), fmt.Sprintf("%x", md5.Sum([]byte("fixture-c")))), "fixture-a", "fixture-c")
			}
			listing := "/api/v2.1/mounts/lab/files/versions?path=" + encoded + "%2Fcheck%2Foriginal"
			get := "/content/api/v2.1/mounts/lab/files/get?path=" + encoded + "%2Fcheck%2Foriginal&version="
			versions := "{\"versions\":[{\"id\":\"a\",\"size\":9,\"modified\":1},{\"id\":\"b\",\"size\":9,\"modified\":2}]}"
			steps = append(steps, reply{listing, versions}, reply{get + "a", "fixture-a"}, reply{get + "b", "fixture-b"}, reply{listing, versions}, steps[10])
			switch fault {
			case "id":
				steps[12].body = strings.Replace(versions, "\"a\"", "\"../dir\"", 1)
			case "duplicate":
				steps[12].body = strings.Replace(versions, "\"b\"", "\"a\"", 1)
			case "changed":
				steps[15].body = "{}"
			case "short":
				steps[13].body = "bad"
			case "wrong":
				steps[13].body = "fixture-c"
			case "current":
				steps[16].body = "{}"
			case "foreign":
				steps[12].body = strings.Replace(versions, "\"id\"", "\"path\":\"/other\",\"id\"", 1)
			}
			calls := 0
			tr := revisionTransport(func(r *http.Request) (*http.Response, error) {
				if calls >= len(steps) || r.Method != "GET" || r.URL.RequestURI() != steps[calls].route || r.URL.Host != "app.koofr.net" {
					t.Fatal("scope")
				}
				data := steps[calls].body
				if calls >= 12 && calls <= 15 && r.Header.Get("X-Koofr-Version") != "2.1" {
					t.Fatal("protocol")
				}
				calls++
				h := http.Header{"Content-Type": {"application/json"}, "Content-Length": {fmt.Sprint(len(data))}}
				code := 200
				if fault == "redirect" && calls == 13 {
					code = 302
				}
				return &http.Response{StatusCode: code, ContentLength: int64(len(data)), Body: io.NopCloser(strings.NewReader(data)), Header: h}, nil
			})
			p := probe{c, "https://app.koofr.net", tr}
			_, _, proof, e := p.history(context.Background(), expected, "lab")
			if fault == "wrong" && (e == nil || !strings.Contains(e.Error(), "matches=current")) {
				t.Fatal("classification")
			}
			if (e == nil) != (fault == "") || fault == "" && (proof == zero || calls != 17) || fault != "" && proof != zero {
				t.Fatalf("wrong evidence %v", e)
			}
		})
	}
}
