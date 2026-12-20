//go:build rangeread

package main

import (
	"bytes"
	"context"
	"crypto/md5"
	"crypto/sha256"
	"fmt"
	"io"
	"mime"
	"net/http"
	"net/url"
	"os"
	"strconv"
	"strings"
	"time"

	"example.org/koofrcontract/internal/catalog"
)

// The controller reserves a complete fixed plan before launching this process.
// A seal binds the exact reviewed build and plan. It is not a secret or a
// substitute for an independent policy and budget outside this process.
func (g grant) rangeSeal(image, plan string) string {
	material := strings.Join([]string{"NativeRange/v1", image, g.email, g.user, g.mount, g.folder, plan}, "\n")
	return fmt.Sprintf("%x", sha256.Sum256([]byte(material)))
}

type rangeReport struct {
	outcome
	content, received, status int
	payload                   []byte
}

func (r rangeReport) print(w io.Writer) {
	fmt.Fprintf(w, "result=%s metadata=%d bytes=%d content=%d received=%d status=%d\n",
		r.result, r.calls, r.bytes, r.content, r.received, r.status)
}

type sampleRead struct {
	name          string
	offset, count int
	whole         bool
}

func rangePlan(plan string) ([]int, []sampleRead) {
	switch plan {
	case "provide":
		return []int{0, 1, 2, 4, 4, 5}, []sampleRead{{"original", 0, 9, true}}
	case "probe":
		return []int{0, 1, 2, 4, 4, 5}, []sampleRead{{"original", 1, 2, false}}
	case "series":
		return []int{0, 1, 2, 3, 4, 3, 4, 5}, []sampleRead{
			{"original", 0, 2, false}, {"original", 3, 2, false}, {"original", 7, 2, false},
			{"original", 3, 2, false}, {"original", 0, 9, true}, {"empty", 0, 0, true},
		}
	}
	return nil, nil
}

func (part sampleRead) interval() string {
	return fmt.Sprintf("%d-%d", part.offset, part.offset+part.count-1)
}

func (part sampleRead) target(s scope) string {
	return "/content/api/v2/mounts/" + s.mount + "/files/get?path=" + url.QueryEscape(s.folder+"/catalog/"+part.name)
}

// Check the actual request against the next immutable slot. Neither the
// response JSON nor caller-supplied file paths contribute a URL or header.
func (part sampleRead) permits(req *http.Request, g grant) bool {
	target := part.target(g.scope)
	if !g.valid() || req.Method != "GET" || req.Host != req.URL.Host || req.URL.String() != origin+target ||
		req.URL.RequestURI() != target || req.URL.Opaque != "" || req.RequestURI != "" || req.Body != nil ||
		req.ContentLength != 0 || len(req.TransferEncoding) != 0 || len(req.Trailer) != 0 {
		return false
	}
	user, password, ok := req.BasicAuth()
	if !ok || user != g.email || password != g.password || req.Header.Get("User-Agent") != "go koofrclient" ||
		req.Header.Get("Accept-Encoding") != "identity" {
		return false
	}
	for _, v := range req.Header {
		if len(v) != 1 {
			return false
		}
	}
	if part.whole {
		return len(req.Header) == 3
	}
	return len(req.Header) == 4 && req.Header.Get("Range") == "bytes="+part.interval()
}

// As in the native reader, a range has an exact status, offset, total and
// length. Never drain a refused response into a log or a fallback reader.
func (part sampleRead) consume(res *http.Response, o *rangeReport) string {
	defer res.Body.Close()
	o.status = res.StatusCode
	if o.status == 401 || o.status == 403 {
		return "auth"
	}
	if part.whole && o.status != 200 || !part.whole && o.status != 206 {
		return "status"
	}
	h := res.Header
	for _, k := range []string{"Location", "Link", "Content-Encoding", "Transfer-Encoding", "Trailer"} {
		if len(h.Values(k)) != 0 {
			return "headers"
		}
	}
	if len(res.TransferEncoding) != 0 || res.Uncompressed || len(res.Trailer) != 0 {
		return "headers"
	}
	if types := h.Values("Content-Type"); len(types) != 0 {
		media, _, err := mime.ParseMediaType(types[0])
		if len(types) != 1 || err != nil || strings.HasPrefix(media, "multipart/") {
			return "headers"
		}
	}
	cr := h.Values("Content-Range")
	if part.whole && len(cr) != 0 || !part.whole && (len(cr) != 1 || cr[0] != "bytes "+part.interval()+"/9") {
		return "interval"
	}
	if cl := h.Values("Content-Length"); len(cl) != 1 || cl[0] != strconv.Itoa(part.count) || res.ContentLength != int64(part.count) {
		return "length"
	}
	data, err := io.ReadAll(io.LimitReader(res.Body, int64(part.count+1)))
	o.received += len(data)
	defer clear(data)
	if err != nil {
		return networkError(err)
	}
	if len(data) != part.count || len(res.Trailer) != 0 {
		return "length"
	}
	expected := "fixture-a"[part.offset : part.offset+part.count]
	if !bytes.Equal(data, []byte(expected)) {
		return "body"
	}
	if part.whole {
		entry := catalog.Sample().Index()[part.name]
		if fmt.Sprintf("%x", md5.Sum(data)) != entry.Hash {
			return "body"
		}
		if part.name == "original" {
			o.payload = bytes.Clone(data)
		}
	}
	return ""
}

func runRanges(ctx context.Context, g grant, plan string, tr http.RoundTripper) rangeReport {
	r := rangeReport{outcome: blank()}
	order, parts := rangePlan(plan)
	if len(parts) == 0 {
		return r
	}
	r.outcome = observe(ctx, g, tr, order, func() string {
		for _, part := range parts {
			if ctx.Err() != nil {
				return networkError(ctx.Err())
			}
			req, err := http.NewRequestWithContext(ctx, "GET", origin+part.target(g.scope), nil)
			if err != nil || r.content >= len(parts) {
				return "protocol"
			}
			req.SetBasicAuth(g.email, g.password)
			req.Header.Set("User-Agent", "go koofrclient")
			req.Header.Set("Accept-Encoding", "identity")
			if !part.whole {
				req.Header.Set("Range", "bytes="+part.interval())
			}
			if !parts[r.content].permits(req, g) {
				return "protocol"
			}
			r.status = 0
			r.content++
			res, err := tr.RoundTrip(req)
			if err != nil {
				return networkError(err)
			}
			if reason := part.consume(res, &r); reason != "" {
				return reason
			}
		}
		return ""
	})
	if r.result == "ok" && r.content != len(parts) {
		r.result = "protocol"
	}
	// Never release bytes before both trailing metadata checks have passed.
	if plan != "provide" || r.result != "ok" {
		clear(r.payload)
		r.payload = nil
	}
	return r
}

func pipeOutput() bool {
	st, err := os.Stdout.Stat()
	return err == nil && st.Mode()&os.ModeNamedPipe != 0
}

// The first line is the only audit record. A private second frame carries
// the validated original to the controller. Never log the second frame.
func (r rangeReport) emit(w io.Writer) {
	r.print(w)
	if r.result == "ok" && r.calls == 6 && r.content == 1 && r.status == 200 &&
		r.received == 9 && bytes.Equal(r.payload, []byte("fixture-a")) {
		_, _ = w.Write(r.payload)
	}
	clear(r.payload)
}

func rangeEntry(args []string) rangeReport {
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	if len(args) == 0 {
		g := grant{scope{"sample", "native", "/ocfd-lab-" + strings.Repeat("a", 32)}, "fixture.invalid", "sample"}
		r := runRanges(ctx, g, "probe", &rangeFixture{})
		if r.result != "ok" {
			return r
		}
		r.print(os.Stdout)
		return runRanges(ctx, g, "series", &rangeFixture{})
	}
	refused := rangeReport{outcome: blank()}
	if len(args) != 1 {
		return refused
	}
	switch args[0] {
	case "--offline-provider":
		if !pipeOutput() {
			return refused
		}
		return runRanges(ctx, grant{scope{"sample", "native", "/ocfd-lab-" + strings.Repeat("a", 32)}, "fixture.invalid", "sample"}, "provide", &rangeFixture{})
	case "--authorized-provide":
		if !pipeOutput() {
			return refused
		}
	case "--authorized-probe", "--authorized-series":
	default:
		return refused
	}
	plan := strings.TrimPrefix(args[0], "--authorized-")
	image := pinnedImage()
	if image == "" {
		return refused
	}
	g, ok := parseBoundGrant(os.Stdin, image, func(g grant) string { return g.rangeSeal(image, plan) })
	if !ok {
		return refused
	}
	tr := transport()
	defer tr.CloseIdleConnections()
	return runRanges(ctx, g, plan, tr)
}

func main() {
	r := rangeReport{outcome: blank()}
	defer func() {
		if recover() != nil {
			r = rangeReport{outcome: blank()}
		}
		r.emit(os.Stdout)
		if r.result != "ok" {
			os.Exit(1)
		}
	}()
	r = rangeEntry(os.Args[1:])
}
