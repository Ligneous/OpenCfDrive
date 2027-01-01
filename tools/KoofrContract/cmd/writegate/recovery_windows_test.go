//go:build windows && writelab && !metadata28 && !delegate29 && !held28

package main

import (
	"bufio"
	"context"
	"crypto/ed25519"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

type dispatchFixture struct {
	Dir, Address, Stop string
	Certificate        []byte
	Public             ed25519.PublicKey
	Proposal           recoveryEnvelope
	Start              int64
	Reviewed           probe.Catalog
}

func (f dispatchFixture) create() (*libraryJournal, recoveryAuthority, probe.Recovery, probe.LibraryRequest) {
	id := func(s string) string { return strings.Repeat(s, 32) }
	version := func(s string) probe.Member {
		m := (probe.LibraryRequest{Path: "held.md", Data: []byte(s)}).Target()
		m.Modified = 1700000000000
		return m
	}
	a := disposalPermit{id("1"), id("2"), id("3"), id("4"), version("prior"), version("current")}
	m := &meter22{dir: filepath.Join(f.Dir, "slots"), valid: func() bool { return true }, count: 0, parent: digest("original"),
		extension: &allowance24{Until: f.Start + 3600}, increment: &increment26{}}
	j := &libraryJournal{meter: m, used: map[string]bool{a.Create: true, a.Replace: true, a.Challenge: true}, fresh: map[string]probe.Member{a.Create: a.First},
		head: libraryEvent{Initialized: true, Index: 8, Requests: 1, Changes: 3, Traffic: digest("past"), Binding: digest("synthetic scope"),
			State: "challenge-held", Members: probe.Catalog{a.Current.Path: a.Current}, Restricted: []string{a.Current.Path}, Disposal: &disposal{Permit: a, Sent: 1},
			Intent: probe.LibraryRequest{Kind: "challenge-remove", Path: a.Current.Path, ID: a.Challenge, Prior: &a.Current}}}
	j.head.Budget.Headroom = 10 << 20
	r := probe.LibraryRequest{Kind: "create", ID: id("5"), Path: "separate.md", Data: []byte("distinct synthetic bytes")}
	r.SHA256 = probe.Hash(r.Data)
	auth := recoveryAuthority{condition: digest("synthetic create-only policy"), revoked: func() bool { return false },
		witness: quarantineWitness{f.Dir, f.Public, digest(j.head), digest("candidate"), digest(usage{Previous: digest(usage{Previous: digest("original"), Limit: 16384, Received: -1}), Limit: 16384, Received: 5}), 1, f.Start + 900}}
	local := x509.NewCertPool()
	cert, e := x509.ParseCertificate(f.Certificate)
	if e != nil {
		panic(e)
	}
	local.AddCert(cert)
	transport := &http.Transport{TLSClientConfig: &tls.Config{RootCAs: local, ServerName: "example.com", MinVersion: tls.VersionTLS12},
		DialContext: func(ctx context.Context, _, _ string) (net.Conn, error) {
			addr, e := net.ResolveTCPAddr("tcp", f.Address)
			if e != nil || !addr.IP.IsLoopback() {
				return nil, candidateDenied
			}
			return (&net.Dialer{}).DialContext(ctx, "tcp", addr.String())
		}}
	network := probe.Recovery{Config: probe.Config{Root: "/ocfd-lab-" + id("f"), Email: "test@example.invalid", Password: "fixture-only", ProtectedMount: "other", ProtectedAccount: digest("excluded")},
		Account: sha256.Sum256([]byte("fixture-user")), Mount: "fixture", TestTransport: transport}
	return j, auth, network, r
}

func TestRecoveryNetworkChild(t *testing.T) {
	if os.Getenv("RECOVERY_CHILD_TEST") != "yes" {
		return
	}
	in := bufio.NewReader(os.Stdin)
	raw, err := in.ReadBytes('\n')
	var f dispatchFixture
	if err != nil || json.Unmarshal(raw, &f) != nil || f.Dir != "" {
		os.Exit(7)
	}
	_, a, n, _ := f.create()
	if (recoveryPipe{in, os.Stdout}).transmit(context.Background(), n, f.Public, a.witness.build, a.condition) != nil {
		os.Exit(19)
	}
	os.Exit(0)
}

func TestRecoveryDispatch(t *testing.T) {
	if os.Getenv("RECOVERY_CHILD_TEST") == "yes" {
		var f dispatchFixture
		if json.NewDecoder(os.Stdin).Decode(&f) != nil {
			os.Exit(7)
		}
		j, a, n, r := f.create()
		if j.meter.load() != nil {
			os.Exit(19)
		}
		a.checkpoint = func(point string) {
			if point == f.Stop {
				if create(filepath.Join(f.Dir, "stop"), []byte(point)) != nil {
					os.Exit(7)
				}
				time.Sleep(45 * time.Second)
				os.Exit(7)
			}
		}
		ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
		child := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestRecoveryNetworkChild$")
		in, e := child.StdinPipe()
		if e != nil {
			os.Exit(7)
		}
		out, e := child.StdoutPipe()
		if e != nil || child.Start() != nil {
			os.Exit(7)
		}
		if json.NewEncoder(in).Encode(dispatchFixture{Address: f.Address, Certificate: f.Certificate, Public: f.Public}) != nil {
			os.Exit(7)
		}
		err := a.execute(ctx, j, []byte("prior"), []byte("current"), f.Reviewed, r, f.Proposal, n.Account,
			digest([]string{n.Mount, n.Config.Root + "/library23", n.Config.Email}), recoveryPipe{out, in})
		in.Close()
		end := child.Wait()
		cancel()
		if err != nil || end != nil {
			os.Exit(19)
		}
		os.Exit(0)
	}
	for _, scenario := range []string{"race", "consumed", "charged", "dispatch", "headers", "body", "observed", "lost", "redirect", "http-error", "conflict", "drift", "wrong-account", "tamper", "manifest", "rollback"} {
		t.Run(scenario, func(t *testing.T) {
			var posts, created atomic.Int32
			dir := t.TempDir()
			server := dispatchServer(t, scenario, &posts, &created)
			defer server.Close()
			pub, priv, _ := ed25519.GenerateKey(nil)
			f := dispatchFixture{Dir: dir, Address: server.Listener.Addr().String(), Stop: scenario, Certificate: server.Certificate().Raw, Public: pub, Start: time.Now().Unix()}
			j, a, n, r := f.create()
			m := j.meter
			if os.Mkdir(m.dir, 0700) != nil || m.reserve(16384) != nil || m.record(5) != nil || m.parent != a.witness.traffic {
				t.Fatal("seed")
			}
			f.Reviewed = probe.Catalog{"held.md": j.head.Disposal.Permit.Current}
			p, e := a.witness.candidate(j, []byte("prior"), []byte("current"), f.Reviewed, r, f.Start, f.Start+300)
			if e != nil {
				t.Fatal("plan")
			}
			d := digest(p)
			f.Proposal = recoveryEnvelope{sealedProposal{p, ed25519.Sign(priv, d[:])}, n.Account, digest([]string{n.Mount, n.Config.Root + "/library23", n.Config.Email}), m.limitsDigest(), a.condition, digest(f.Reviewed), nil}
			d = f.Proposal.signed()
			f.Proposal.Signature = ed25519.Sign(priv, d[:])
			if scenario == "manifest" {
				f.Reviewed = nil
			}
			if scenario == "tamper" {
				f.Proposal.Scope = digest("changed")
			}
			if scenario == "rollback" {
				if os.WriteFile(filepath.Join(m.dir, "0001.json"), []byte("{}"), 0600) != nil {
					t.Fatal("rollback")
				}
			}
			child := func(kill bool) int {
				ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
				defer cancel()
				cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestRecoveryDispatch$")
				cmd.Env = append(os.Environ(), "RECOVERY_CHILD_TEST=yes")
				raw, _ := json.Marshal(f)
				cmd.Stdin = strings.NewReader(string(raw))
				if cmd.Start() != nil {
					return 7
				}
				if kill {
					for missingRecord(filepath.Join(dir, "stop")) && ctx.Err() == nil {
						time.Sleep(10 * time.Millisecond)
					}
					if ctx.Err() != nil || cmd.Process.Kill() != nil {
						cmd.Wait()
						return 7
					}
					cmd.Wait()
					return 8
				}
				cmd.Wait()
				return cmd.ProcessState.ExitCode()
			}
			want := int32(1)
			switch scenario {
			case "race":
				ch := make(chan int, 2)
				for range 2 {
					go func() { ch <- child(false) }()
				}
				x, y := <-ch, <-ch
				if !(x == 0 && y == 19 || x == 19 && y == 0) {
					t.Fatal("exclusive send", x, y)
				}
			case "consumed", "charged", "dispatch", "headers", "body", "observed":
				if scenario == "consumed" || scenario == "charged" || scenario == "dispatch" {
					want = 0
				}
				if child(true) != 8 {
					t.Fatal("checkpoint")
				}
			default:
				if scenario == "wrong-account" || scenario == "manifest" || scenario == "tamper" || scenario == "rollback" {
					want = 0
				}
				if child(false) != 19 {
					t.Fatal("must reject")
				}
			}
			if child(false) != 19 || posts.Load() != want || digest(j.head) != a.witness.history || j.reserve(r) == nil {
				t.Fatal("replay or wrong sends", posts.Load())
			}
			if scenario == "race" || scenario == "body" || scenario == "http-error" || scenario == "conflict" {
				id := f.Proposal.Proposal.Plan.Review.Incident
				saved, err := readLabFile(filepath.Join(dir, "isolate-"+id+".body"), 32768)
				var reply protectedReply
				if err != nil || json.Unmarshal(saved, &reply) != nil || reply.Evidence.Payload != nil || !reply.Evidence.Complete {
					t.Fatal("receipt")
				}
				decrypted, err := protectLab(reply.Sealed, receiptPurpose+id, false)
				if err != nil || len(decrypted) != reply.Evidence.Bytes+1 || decrypted[0] != 1 || sha256.Sum256(decrypted[1:]) != reply.Evidence.Body {
					t.Fatal("original bytes")
				}
			}
			if scenario != "consumed" && scenario != "manifest" && scenario != "tamper" && scenario != "rollback" {
				rec, err := readReservation(a.witness, f.Proposal)
				fresh, _, _, _ := f.create()
				if err != nil || fresh.meter.load() != nil || fresh.meter.count != 17 || fresh.meter.parent != rec.After {
					t.Fatal("meter continuity")
				}
			}
		})
	}
}

func dispatchServer(t *testing.T, scenario string, posts, created *atomic.Int32, afterCommit ...func()) *httptest.Server {
	arrived := make(chan struct{})
	paired := scenario == "collision" || scenario == "both" || scenario == "ambiguous" || scenario == "lost-pair"
	return httptest.NewTLSServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		const mount = `{"id":"fixture","type":"device","origin":"hosted","online":true,"isPrimary":true,"isShared":false,"owner":{"email":"test@example.invalid","id":"fixture-user"},"users":[{"id":"fixture-user"}],"groups":[],"permissions":{"OWNER":true,"READ":true,"WRITE":true},"canUpload":true,"canWrite":true,"spaceUsed":1,"spaceTotal":256,"overQuota":false,"almostOverQuota":false}`
		obj := func(key, content string) map[string]any {
			m := (probe.LibraryRequest{Path: key, Data: []byte(content)}).Target()
			return map[string]any{"name": key, "type": "file", "size": m.Size, "modified": 1700000000000, "hash": m.MD5}
		}
		held := obj("held.md", "current")
		payload := "distinct synthetic bytes"
		if paired {
			payload = strings.Repeat("A", 36)
		}
		item := obj("separate.md", payload)
		w.Header().Set("Content-Type", "application/json")
		if r.Host != "app.koofr.net" {
			t.Error("unexpected host")
			w.WriteHeader(403)
			return
		}
		q := r.URL.Query()
		const api = "/api/v2/mounts/fixture"
		root := "/ocfd-lab-" + strings.Repeat("f", 32) + "/library23"
		switch r.URL.Path {
		case "/api/v2/user":
			uid := "fixture-user"
			if scenario == "wrong-account" {
				uid = "other"
			}
			json.NewEncoder(w).Encode(map[string]string{"id": uid, "email": "test@example.invalid"})
		case "/api/v2/mounts":
			fmt.Fprint(w, `{"mounts":[`+mount+`]}`)
		case api:
			fmt.Fprint(w, mount)
		case "/api/v2/shared":
			fmt.Fprint(w, `{"files":[]}`)
		case api + "/files/list":
			if q.Get("path") != root {
				t.Error("list scope")
			}
			items := []any{held}
			if created.Load() > 0 {
				items = append(items, item)
			}
			json.NewEncoder(w).Encode(map[string]any{"files": items})
		case api + "/files/info":
			if q.Get("path") == root+"/held.md" {
				json.NewEncoder(w).Encode(held)
			} else if q.Get("path") == root+"/separate.md" {
				json.NewEncoder(w).Encode(item)
			} else {
				t.Error("stat scope")
			}
		case "/content" + api + "/files/put":
			if posts.Add(1) == 2 && paired {
				close(arrived)
			}
			if len(q) != 4 || r.Method != "POST" || q.Get("path") != root || q.Get("filename") != "separate.md" || q.Get("autorename") != "false" || q.Get("info") != "true" {
				t.Error("unsafe post")
				w.WriteHeader(400)
				return
			}
			f, h, e := r.FormFile("file")
			if e != nil {
				t.Error("multipart")
				return
			}
			defer f.Close()
			b, _ := io.ReadAll(f)
			if paired {
				select {
				case <-arrived:
				case <-time.After(10 * time.Second):
					t.Error("concurrent POST missing")
					w.WriteHeader(503)
					return
				}
				if string(b) == strings.Repeat("B", 36) && h.Filename == "separate.md" {
					if scenario == "lost-pair" {
						c, _, _ := w.(http.Hijacker).Hijack()
						c.Close()
						return
					}
					if scenario == "ambiguous" {
						w.WriteHeader(400)
						return
					}
					if scenario == "both" {
						json.NewEncoder(w).Encode(obj("separate.md", string(b)))
						return
					}
					w.WriteHeader(409)
					return
				}
			}
			if h.Filename != "separate.md" || string(b) != payload {
				t.Error("body")
			}
			if scenario == "conflict" {
				w.WriteHeader(409)
				return
			}
			if scenario == "redirect" {
				w.Header().Set("Location", "/wrong")
				w.WriteHeader(307)
				return
			}
			if scenario == "http-error" {
				w.WriteHeader(503)
				return
			}
			created.Add(1)
			if scenario == "sender-killed" {
				afterCommit[0]()
				select {
				case <-r.Context().Done():
				case <-time.After(30 * time.Second):
					t.Error("sender did not disconnect")
				}
				return
			}
			if scenario == "lost" {
				c, _, _ := w.(http.Hijacker).Hijack()
				c.Close()
				return
			}
			json.NewEncoder(w).Encode(item)
		case "/content" + api + "/files/get":
			if q.Get("path") != root+"/separate.md" {
				t.Error("content scope")
			}
			b := payload
			if scenario == "drift" {
				b = "Distinct synthetic bytes"
			}
			fmt.Fprint(w, b)
		default:
			t.Error("unexpected route")
			w.WriteHeader(404)
		}
	}))

}
