//go:build writelab

package writeprobe

import (
	"context"
	"net/http"
	"net/url"
	"strings"
	"time"
)

// Check the actual outgoing request, including its canonical raw query. Neither
// a valid account nor a successful inventory check grants a content capability.
type inspectionTransport struct {
	next                  http.RoundTripper
	mount, root, selected string
}

func (t inspectionTransport) RoundTrip(r *http.Request) (*http.Response, error) {
	if r.Method != http.MethodGet || r.Body != nil || r.URL == nil ||
		r.URL.Scheme != "https" || r.URL.Host != "app.koofr.net" || r.Host != r.URL.Host ||
		r.URL.User != nil || r.URL.Fragment != "" || r.URL.Opaque != "" || r.URL.RawPath != "" ||
		r.URL.ForceQuery || r.ContentLength != 0 || len(r.TransferEncoding) != 0 {
		return nil, invalid
	}
	base := "/api/v2/mounts/" + t.mount
	switch r.URL.Path {
	case "/api/v2/user", "/api/v2/mounts", "/api/v2/shared", base:
		if r.URL.RawQuery != "" {
			return nil, invalid
		}
	case base + "/files/info", base + "/files/list":
		key := r.URL.Query().Get("path")
		rel, ok := strings.CutPrefix(key, t.root+"/")
		if !ok || !SafeRelative(rel) || (rel != t.selected && !strings.HasPrefix(rel, t.selected+"/")) ||
			r.URL.RawQuery != "path="+url.QueryEscape(key) {
			return nil, invalid
		}
	default:
		return nil, invalid
	}
	return t.next.RoundTrip(r)
}

// Reuse identity validation and HTTP metering. Unlike the historical incident
// observer this does not inspect trash, retained samples or sibling directories.
func ConnectInspection(ctx context.Context, c Config, prior Evidence, selected string) (*Workspace, error) {
	if !metadataOnly || prior.Account == zero || !identifier.MatchString(prior.Mount) || !SafeRelative(selected) {
		return nil, invalid
	}
	c.libraryRoot, c.expanded = true, true
	p := endpoint(c)
	transport := p.transport.(*http.Transport)
	transport.DisableKeepAlives = false
	transport.MaxIdleConnsPerHost = 1
	transport.IdleConnTimeout = 20 * time.Second
	transport.ForceAttemptHTTP2 = false
	stats := &Metrics{}
	prefix := c.Root + "/library23"
	p.transport = inspectionTransport{transport23{transport, stats}, prior.Mount, prefix, selected}
	e, err := p.inspect(ctx, prior.Account, prior.Mount, 3)
	if err != nil || e.Account != prior.Account || e.Mount != prior.Mount || e.Tree != zero || e.Recovery != zero {
		transport.CloseIdleConnections()
		return nil, invalid
	}
	return &Workspace{p, e.Mount, "/api/v2/mounts/" + e.Mount + "/files/", prefix, transport, stats}, nil
}
