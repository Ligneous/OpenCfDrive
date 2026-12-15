package main

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"example.org/koofrcontract/internal/catalog"
)

func native(t *testing.T) client {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()
	c, e := prepare(ctx, os.Getenv("READGATE_RCLONE"), t.TempDir())
	if e != nil {
		t.Fatal(e)
	}
	return c
}

func TestNative(t *testing.T) {
	c := native(t)
	ctx, cancel := context.WithTimeout(context.Background(), 30*time.Second)
	defer cancel()
	var audit bytes.Buffer
	started := time.Now()
	err := verify(ctx, c, catalog.Sample(), &audit)
	t.Log(audit.String(), time.Since(started))
	if err != nil || !strings.Contains(audit.String(), "accepted=9 rejected=0") {
		t.Fatal("native verification")
	}
}

// A separate, deliberately less strict server characterizes what RC alone
// accepts. No rejected response here is ever used as a catalog.
func TestRawBackend(t *testing.T) {
	c := native(t)
	for _, fault := range []string{"missing-hash", "duplicate", "omission", "continuation", "denied", "timeout", "cancel", "disconnect", "redirect", "root-error", "wrong-mount"} {
		t.Run(fault, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
			defer cancel()
			var calls, other, lists atomic.Int32
			cat := catalog.Sample()
			g := newGate("", c.pass, cat)
			srv := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				calls.Add(1)
				if r.Method != "GET" || r.Header.Get("Authorization") != g.auth {
					other.Add(1)
					return
				}
				w.Header().Set("Content-Type", "application/json")
				switch r.RequestURI {
				case mounts:
					if fault == "wrong-mount" {
						w.Write([]byte(`{"mounts":[{"id":"other","isPrimary":true}]}`))
						return
					}
				case info:
					// A fresh connection removes the transport stale-socket retry from the timeout case.
					if fault == "timeout" {
						w.Header().Set("Connection", "close")
					}
					if fault == "root-error" {
						w.WriteHeader(403)
						return
					}
				case listing:
					lists.Add(1)
					rows := catalog.Sample().Files
					doc := map[string]any{"files": rows}
					switch fault {
					case "missing-hash":
						rows[0].Hash = ""
					case "duplicate":
						rows[1] = rows[0]
					case "omission":
						doc["files"] = rows[1:]
					case "continuation":
						doc["files"] = rows[1:]
						doc["next"] = "more"
					case "denied":
						w.WriteHeader(403)
						return
					case "timeout":
						<-r.Context().Done()
						return
					case "cancel":
						cancel()
						<-r.Context().Done()
						return
					case "disconnect":
						conn, _, _ := w.(http.Hijacker).Hijack()
						conn.Close()
						return
					case "redirect":
						http.Redirect(w, r, "/other", 302)
						return
					}
					json.NewEncoder(w).Encode(doc)
					return
				default:
					other.Add(1)
					w.WriteHeader(403)
					return
				}
				w.Write(g.replies[r.RequestURI])
			}))
			defer srv.Close()
			b, e := c.query(ctx, srv.URL, "")
			t.Logf("calls=%d other=%d rc_success=%t", calls.Load(), other.Load(), e == nil)
			if fault == "redirect" {
				if e == nil || other.Load() != 1 || calls.Load() != 4 {
					t.Fatal("unexpected redirect disposition")
				}
				return
			}
			// On a reused connection this build tries a failed GET again.
			if fault == "timeout" && (calls.Load() != 3 || lists.Load() != 1) {
				t.Fatal("timeout on fresh connection retried")
			}
			if fault == "disconnect" {
				if e == nil || calls.Load() != 4 || lists.Load() != 2 || other.Load() != 0 {
					t.Fatal("unexpected retry behavior")
				}
				return
			}
			if other.Load() != 0 || calls.Load() > 3 {
				t.Fatal("extra operation")
			}
			switch fault {
			case "missing-hash", "duplicate", "omission", "continuation":
				if e != nil || check(b, "", cat) == nil {
					t.Fatal("expected RC success but refused evidence")
				}
			case "root-error":
				if e != nil || check(b, "", cat) != nil {
					t.Fatal("unexpected root behavior")
				}
			default:
				if e == nil {
					t.Fatal("expected error")
				}
			}
		})
	}
}

func TestClosedGateway(t *testing.T) {
	c := native(t)
	s := httptest.NewServer(http.NotFoundHandler())
	s.Close()
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	if _, e := c.query(ctx, s.URL, ""); e == nil {
		t.Fatal("unexpected fallback")
	}
}
