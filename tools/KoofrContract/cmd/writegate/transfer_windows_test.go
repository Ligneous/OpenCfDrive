//go:build windows && writelab && managed33 && hosted33 && !metadata28 && !delegate29 && !held28

package main

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"

	probe "example.org/koofrcontract/internal/writeprobe"
)

const scaledPrefix34 = 7321

type donor34 struct {
	Dir      string
	First    libraryEvent
	Base     allowance24
	Increase increment26
	Approval approval34
	B        binding33
}

func (x donor34) debit(stop func(string)) ([]byte, error) {
	m := &meter22{extension: &x.Base, increment: &x.Increase, dir: filepath.Join(x.Dir, "slots"), valid: func() bool { return true }}
	return debit34(x.First, x.Dir, m, x.B, x.Approval, stop)
}

func history34(t *testing.T, b binding33, image string, count int) donor34 {
	t.Helper()
	dir := t.TempDir()
	for _, sub := range []string{"journal", "witness", "slots"} {
		if os.Mkdir(filepath.Join(dir, sub), 0700) != nil {
			t.Fatal("source")
		}
	}
	first := libraryEvent{Binding: digest([][32]byte{b.Account, b.scope34()}), Members: probe.Catalog{}}
	first.Budget.Objects = 2
	first.Budget.Bytes = 127
	first.Budget.Uploaded = 175
	first.Budget.Displaced = 48
	m := &meter22{dir: filepath.Join(dir, "slots"), parent: digest("fixture meter"), valid: func() bool { return true }, extension: &allowance24{}, increment: &increment26{}}
	m.extension.Origin = m.parent
	m.extension.Until = b.Issued + 3600
	j := &libraryJournal{dir: dir, head: first, meter: m}
	fill := func(end int) {
		// Bulk initialization writes the same numbered hash-linked rows. All
		// reservations under test below use the normal durable append path.
		for m.count < end {
			limit := 16384
			if m.count%31 == 0 {
				limit = 41
			}
			received := m.count % limit
			if m.count%79 == 0 {
				received = -2
			}
			for k, n := range []int{-1, received} {
				row := usage{m.parent, limit, n}
				raw, _ := json.Marshal(row)
				if os.WriteFile(filepath.Join(m.dir, fmt.Sprintf("%04d.json", 2*m.count+k)), raw, 0600) != nil {
					t.Fatal("prefix")
				}
				m.parent = digest(row)
			}
			m.pending = limit
			if received < 0 {
				received = limit
			}
			if !m.consume(received) {
				t.Fatal("charge")
			}
		}
	}
	small, large := 3, 9
	firstIndex, secondIndex := 1, 2
	if count > 6000 {
		small, large = 1898, 5150
		firstIndex, secondIndex = 65, 130
	}
	fill(small)
	for j.head.Index < firstIndex {
		if j.mark("bound") != nil {
			t.Fatal("first")
		}
	}
	m.extension.Index = j.head.Index
	m.extension.Journal = digest(j.head)
	m.extension.Count, m.extension.Content, m.extension.Total, m.extension.Traffic = m.count, m.content, m.total, m.parent
	fill(large)
	for j.head.Index < secondIndex {
		if j.mark("confirmed") != nil {
			t.Fatal("next")
		}
	}
	*m.increment = increment26{Parent: digest(m.extension), Traffic: m.parent, Journal: digest(j.head), Count: m.count, Content: m.content, Total: m.total, Index: j.head.Index}
	fill(count - 3)
	for i := 0; i < (secondIndex / 5); i++ {
		next := j.head
		next.Changes++
		next.State = "reserved"
		next.Intent = probe.LibraryRequest{ID: fmt.Sprintf("%032x", i+1000), Path: "earlier.txt", Kind: "replace"}
		if j.append(next) != nil || j.mark("confirmed") != nil {
			t.Fatal("old events")
		}
	}
	held := b.Held
	for i, id := range []string{held.Create, held.Replace, held.Challenge} {
		next := j.head
		next.Changes++
		next.State = "reserved"
		next.Intent = probe.LibraryRequest{Kind: []string{"create", "replace", "challenge-remove"}[i], Path: held.Current.Path, ID: id}
		next.Disposable = ""
		if i == 2 {
			next.Intent.Prior = &held.Current
		}
		if j.append(next) != nil {
			t.Fatal("history")
		}
		if i == 2 {
			next.State = "challenge-held"
			next.Disposal = &disposal{Permit: held, Sent: 1}
			next.Restricted = []string{held.Current.Path}
			next.Budget.Headroom = 10 << 20
			if j.append(next) != nil {
				t.Fatal("hold")
			}
			break
		}
		next.State = "answered"
		if j.append(next) != nil {
			t.Fatal("history")
		}
		next.State = "confirmed"
		next.Initialized = true
		obj := held.Current
		if i == 0 {
			obj = held.First
			next.Disposable = id
		}
		next.Members = probe.Catalog{obj.Path: obj}
		if j.append(next) != nil {
			t.Fatal("history")
		}
	}

	fill(count)
	approval := approval34{ID: strings.Repeat("7", 32), Image: image, Request: digest(b), Before: cursorOf34(m), Source: digest(j.head), Origin: m.extension.Origin, Limits: m.limitsDigest(), Until: b.Issued + 890}
	return donor34{dir, first, *m.extension, *m.increment, approval, b}
}

func TestTransfer34(t *testing.T) {
	if x := os.Getenv("TEST_CUT34"); x != "" {
		rel, errRel := filepath.Rel(os.TempDir(), x)
		if errRel != nil || !filepath.IsLocal(rel) || !strings.HasPrefix(rel, "TestTransfer34") {
			t.Fatal("dir")
		}
		data, e := os.ReadFile(filepath.Join(x, "fixture"))
		var donor donor34
		if e != nil || json.Unmarshal(data, &donor) != nil || donor.Dir != x || donor.B.Email != "test@example.invalid" {
			t.Fatal("fixture")
		}
		_, err := donor.debit(func(point string) {
			if point == os.Getenv("KILL_CUT34") {
				os.Exit(81)
			}
		})
		if err != nil {
			os.Exit(82)
		}
		return
	}
	server := httptest.NewTLSServer(nil)
	defer server.Close()
	for _, mode := range []string{"race", "witness", "journal", "reserved", "charged", "tip", "copy", "stale", "reinstall", "anchor", "limit"} {
		t.Run(mode, func(t *testing.T) {
			var b binding33
			if json.Unmarshal(serviceRequest33(t, server.Listener.Addr().String(), server.Certificate().Raw), &b) != nil {
				t.Fatal("binding")
			}
			donor := history34(t, b, strings.Repeat("a", 64), 21)
			switch mode {
			case "tip":
				donor.Approval.Before.Requests--
			case "copy":
				if os.Rename(filepath.Join(donor.Dir, "witness", "0002.bin"), filepath.Join(donor.Dir, "aside")) != nil {
					t.Fatal("copy")
				}
			case "stale":
				donor.Approval.Until = time.Now().Unix() - 1
			case "anchor":
				donor.Approval.Source = digest("other")
			case "limit":
				donor.Increase.Content++
			case "reinstall":
				raw, err := donor.debit(nil)
				var h handoff34
				if err != nil || json.Unmarshal(raw, &h) != nil || !h.valid(b, donor.Approval.Image, donor.Approval.ID) || h.valid(b, donor.Approval.Image, strings.Repeat("4", 32)) {
					t.Fatal("bind")
				}
				h.After.Content++
				if h.valid(b, donor.Approval.Image, donor.Approval.ID) {
					t.Fatal("after")
				}
			default:
				raw, _ := json.Marshal(donor)
				if create(filepath.Join(donor.Dir, "fixture"), raw) != nil {
					t.Fatal("fixture")
				}
				ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
				defer cancel()
				codes := make(chan int, 2)
				n := 1
				if mode == "race" {
					n = 2
				}
				for i := 0; i < n; i++ {
					go func() {
						child := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestTransfer34$")
						child.Stdout = os.Stdout
						child.Stderr = os.Stderr
						child.Env = append(os.Environ(), "TEST_CUT34="+donor.Dir, "KILL_CUT34="+mode)
						if child.Run() == nil {
							codes <- 0
						} else if child.ProcessState == nil {
							codes <- 1
						} else {
							codes <- child.ProcessState.ExitCode()
						}
					}()
				}
				code := <-codes
				if n == 1 && code != 81 || n == 2 && code+<-codes != 82 {
					t.Fatal("child outcome", code)
				}
			}
			if _, err := donor.debit(nil); err == nil {
				t.Fatal("replay or broken state")
			}
		})
	}
}
