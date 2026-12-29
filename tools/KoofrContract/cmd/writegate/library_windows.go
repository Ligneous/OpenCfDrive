//go:build windows && writelab

package main

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"maps"
	"os"
	"path/filepath"
	"slices"
	"strings"
	"time"

	"example.org/koofrcontract/internal/reservation"
	"example.org/koofrcontract/internal/strict"
	probe "example.org/koofrcontract/internal/writeprobe"
)

type libraryEvent struct {
	Previous, Traffic [32]byte
	Requests          int
	Binding           [32]byte
	Index, Changes    int
	State             string
	Budget            reservation.Budget
	Initialized       bool
	Members           probe.Catalog
	Intent            probe.LibraryRequest
	Target            probe.Member
	Restricted        []string           `json:",omitempty"`
	Retired           []probe.Retirement `json:",omitempty"`
	Disposal          *disposal          `json:",omitempty"`
	Disposable        string             `json:",omitempty"`
}
type libraryJournal struct {
	dir   string
	meter *meter22
	head  libraryEvent
	used  map[string]bool
	fresh map[string]probe.Member
}
type libraryReply struct {
	WriteHold   bool               `json:",omitempty"`
	Retired     []probe.Retirement `json:",omitempty"`
	State, ID   string
	Members     probe.Catalog
	Data        []byte
	Stats       *probe.Metrics
	Remaining   int
	Expires     int64
	OpenObjects int
	ChangesLeft int
	Restricted  []string `json:",omitempty"`
}

func (j *libraryJournal) append(next libraryEvent) error {
	next.Index = j.head.Index + 1
	next.Previous = digest(j.head)
	next.Traffic = j.meter.parent
	next.Requests = j.meter.count
	if next.Intent.Data != nil || next.Index > 850 || j.meter.pending != 0 {
		return candidateDenied
	}
	b, err := json.Marshal(next)
	if err != nil {
		return candidateDenied
	}
	raw, err := seal(b)
	if err != nil {
		return candidateDenied
	}
	for _, name := range []string{"witness", "journal"} {
		file := filepath.Join(j.dir, name, fmt.Sprintf("%04d.bin", next.Index))
		if create(file, raw) != nil {
			return candidateDenied
		}
		got, err := readLabFile(file, 1<<20)
		if err != nil || !bytes.Equal(raw, got) {
			return candidateDenied
		}
	}
	j.head = next
	return nil
}

func (j *libraryJournal) load() error {
	j.used = map[string]bool{}
	j.fresh = map[string]probe.Member{}
	a, e := os.ReadDir(filepath.Join(j.dir, "journal"))
	b, f := os.ReadDir(filepath.Join(j.dir, "witness"))
	if e != nil || f != nil || len(a) == 0 || len(a) != len(b) || len(a) > 850 {
		return candidateDenied
	}
	for i, entry := range a {
		name := fmt.Sprintf("%04d.bin", i+1)
		if entry.Name() != name || b[i].Name() != name {
			return candidateDenied
		}
		x, err := readLabFile(filepath.Join(j.dir, "journal", name), 1<<20)
		y, other := readLabFile(filepath.Join(j.dir, "witness", name), 1<<20)
		if err != nil || other != nil || !bytes.Equal(x, y) {
			return candidateDenied
		}
		plain, err := unseal(x)
		var v libraryEvent
		if err != nil || json.Unmarshal(plain, &v) != nil || v.Index != i+1 || v.Previous != digest(j.head) || v.Binding != j.head.Binding ||
			v.Requests > j.meter.count || v.Requests < j.head.Requests || v.Changes < j.head.Changes || v.Changes > j.meter.maxChanges() {
			return candidateDenied
		}
		if v.Disposable != "" && v.Disposable == v.Intent.ID && v.State == "confirmed" &&
			v.Intent.Kind == "create" && j.head.State == "answered" && j.head.Intent.ID == v.Intent.ID {
			j.fresh[v.Intent.ID] = v.Members[v.Intent.Path]
		}
		if v.State == "reserved" {
			if j.used[v.Intent.ID] || v.Intent.ID == "" {
				return candidateDenied
			}
			j.used[v.Intent.ID] = true
		}
		if a := j.meter.increment; a != nil && v.Index == a.Index && digest(v) != a.Journal {
			return candidateDenied
		}
		if a := j.meter.extension; a != nil && v.Index == a.Index && digest(v) != a.Journal {
			return candidateDenied
		}
		j.head = v
	}
	if a := j.meter.extension; a != nil && j.head.Index < a.Index {
		return candidateDenied
	}
	if a := j.meter.increment; a != nil && j.head.Index < a.Index {
		return candidateDenied
	}
	if j.head.Requests < 1 {
		return candidateDenied
	}
	raw, err := readLabFile(filepath.Join(j.meter.dir, fmt.Sprintf("%04d.json", 2*j.head.Requests-1)), 512)
	if err != nil || sha256.Sum256(raw) != j.head.Traffic {
		return candidateDenied
	}
	return nil
}
func (h libraryEvent) heldObservation(r probe.LibraryRequest) bool {
	return h.State == "challenge-held" && h.Disposal != nil && h.Intent.Kind == "challenge-remove" &&
		slices.Contains(h.Restricted, h.Intent.Path) && (r.Kind == "inspect" || r.Kind == "list" || r.Kind == "get") &&
		!slices.Contains(h.Restricted, r.Path) && r.Validate(h.Members, h.Initialized)
}

func (j *libraryJournal) reserve(r probe.LibraryRequest) error {
	next := j.head
	if next.State == "challenge-held" {
		return candidateDenied
	}
	if j.used[r.ID] || next.Changes >= j.meter.maxChanges() || len(r.Data) > j.meter.maxFile() || !r.Validate(next.Members, next.Initialized) || r.Kind == "list" || r.Kind == "get" || r.Kind == "inspect" {
		return candidateDenied
	}
	next.Target = r.Target()
	next.Disposal = nil
	next.Disposable = ""
	if r.Kind == "create" && j.meter.increment != nil && disposableAtCreation(r) {
		next.Disposable = r.ID
	}
	next.Changes++
	if r.Prior == nil {
		next.Budget.Objects++
	} else {
		next.Budget.Bytes -= r.Prior.Size
		next.Budget.Displaced += r.Prior.Size
		next.Budget.Headroom -= r.Prior.Size
	}
	next.Budget.Uploaded += next.Target.Size
	next.Budget.Bytes += next.Target.Size
	var objects, space, upload, displaced int64 = 20, 16 << 20, 128 << 20, 16 << 20
	if j.meter.extension != nil {
		objects, space, upload, displaced = 100, 128<<20, 512<<20, 64<<20
	}
	if next.Budget.Objects > objects || next.Budget.Bytes > space || next.Budget.Uploaded > upload || next.Budget.Displaced > displaced || next.Budget.Headroom < 0 {
		return candidateDenied
	}
	r.Data = nil
	next.Intent = r
	next.State = "reserved"
	return j.append(next)
}
func (j *libraryJournal) mark(label string) error {
	next := j.head
	next.State = label
	return j.append(next)
}

func readLibraryRequest(input io.Reader) (probe.LibraryRequest, error) {
	var r probe.LibraryRequest
	raw, err := io.ReadAll(io.LimitReader(input, 46<<20))
	if err != nil || len(raw) >= 46<<20 || !strict.UniqueJSON(raw) {
		return r, candidateDenied
	}
	decoder := json.NewDecoder(bytes.NewReader(raw))
	decoder.DisallowUnknownFields()
	if decoder.Decode(&r) != nil {
		return r, candidateDenied
	}
	return r, nil
}

func serveLibrary(cmd, dir string, image, parent pin, previous reservation.Extension, m *meter22) error {
	tip, total, since, err := previous.LibraryAnchor()
	if err != nil || m.pending != 0 || !m.valid() {
		return candidateDenied
	}
	binding := digest([][32]byte{tip, parent.Image, parent.Policy, previous.Binding})
	j := libraryJournal{dir: filepath.Join(dir, "library23"), meter: m, head: libraryEvent{Binding: binding, Changes: 19, Budget: total, Members: probe.Catalog{}}}
	grant := digest([][32]byte{binding, image.Image, image.Policy})
	record := filepath.Join(dir, fmt.Sprintf("library23-%x.dpapi", grant))
	if cmd == "extend26" {
		return j.extend(dir)
	}
	if cmd == "bind23" {
		if _, e := os.Lstat(j.dir); os.IsNotExist(e) {
			for _, p := range []string{j.dir, filepath.Join(j.dir, "witness"), filepath.Join(j.dir, "journal")} {
				if os.Mkdir(p, 0700) != nil {
					return candidateDenied
				}
			}
			if j.mark("bound") != nil {
				return candidateDenied
			}
			j.head = libraryEvent{Binding: binding, Changes: 19, Budget: total, Members: probe.Catalog{}}
		}
		if j.load() != nil {
			return candidateDenied
		}
		approval, err := seal(grant[:])
		if err != nil || create(record, approval) != nil {
			return candidateDenied
		}
		fmt.Println("bound-with-existing-budget")
		return nil
	}
	if cmd == "bind24" || cmd == "stream24" || cmd == "library24" || cmd == "retire27" {
		if e := bindBuild24(&j, cmd, dir, grant); e != nil || cmd == "bind24" {
			return e
		}
	} else {
		proof, err := readLabFile(record, 4096)
		if err != nil {
			return candidateDenied
		}
		plain, err := unseal(proof)
		if err != nil || !bytes.Equal(plain, grant[:]) || j.load() != nil {
			return candidateDenied
		}
	}
	var pipe io.Reader = os.Stdin
	if cmd == "stream24" {
		pipe = active24.input
	}
	r, err := readLibraryRequest(pipe)
	if err != nil {
		return err
	}
	ctx, cancel := context.WithTimeout(context.Background(), 120*time.Second)
	defer cancel()
	h := j.head
	if cmd == "retire27" {
		return j.retire(ctx, previous, since, r)
	}
	held := h.heldObservation(r)
	if !held && h.Disposal != nil && (h.State != "confirmed" || r.Kind == "review" || r.Kind == "retain") {
		return candidateDenied
	}
	isolate := r.Kind == "retain" && h.Initialized && h.Intent.Kind == "create" && !h.Target.Dir &&
		(h.State == "answered" || h.State == "restricted")
	reconcile := (isolate || r.Kind == "review") && r.ID != "" && r.ID == h.Intent.ID && len(r.Data) == 0 && r.Path == "" && r.Prior == nil && r.SHA256 == ""
	if !held && !slices.Contains([]string{"bound", "confirmed", "refused", "unsent", "restricted"}, h.State) && !reconcile {
		return errors.New("review-required")
	}
	if reconcile && h.State == "reserved" {
		if j.mark("unsent") != nil {
			return candidateDenied
		}
		return json.NewEncoder(os.Stdout).Encode(libraryReply{State: "unsent", ID: r.ID})
	}
	pending := reconcile && (h.State == "dispatch" || h.State == "answered")
	if !reconcile && (!r.Validate(h.Members, h.Initialized) || j.used[r.ID]) {
		return candidateDenied
	}
	if !reconcile && slices.ContainsFunc(h.Restricted, func(k string) bool { return strings.EqualFold(k, r.Path) }) {
		return candidateDenied
	}
	if reconcile && !pending && h.State != "confirmed" && !isolate {
		return candidateDenied
	}
	write := !reconcile && r.Kind != "list" && r.Kind != "get" && r.Kind != "inspect"
	maxBody := int64(0)
	if write {
		maxBody = int64(len(r.Data))
	} else if pending {
		maxBody = h.Target.Size
	} else if r.Kind == "get" {
		maxBody = r.Prior.Size
	}
	reserve := max(56, 26+len(h.Members)*2)
	if maxBody > int64(m.maxFile()) || m.count+reserve > m.maxRequests() || m.total+reserve*16384+int(maxBody) > m.maxTotal() || m.content+int(maxBody)+2 > m.maxContent() {
		return errors.New("allowance")
	}
	// The original meter conservatively charges a lost response. Never
	// close a mutation reservation here or retry a failed request.
	defer func() {
		if m.pending != 0 {
			_ = m.append(-2)
		}
	}()
	cfg := previous.Candidate
	cfg.Retired = slices.Clone(h.Retired)
	cfg.Progress = func(sent bool, n int) { fmt.Fprintf(os.Stderr, "bytes %t %d\n", sent, n) }
	var pool *probe.LibraryPool
	if cmd == "stream24" {
		pool = &active24.pool
	}
	w, err := probe.ConnectLibrary(ctx, cfg, previous.Empty, since, h.Initialized || pending, pool)
	if err != nil {
		return err
	}
	if pool == nil {
		defer w.Close()
	}
	reply := libraryReply{State: "observed", ID: r.ID, Stats: w.Stats, Restricted: h.Restricted, WriteHold: held}
	if m.extension != nil {
		reply.Expires = m.extension.Until
	}
	if !pending && h.Initialized {
		var rows probe.Catalog
		var e error
		if r.Kind == "inspect" {
			rows, e = w.Inspect(ctx, h.Members, r.Path)
			reply.Restricted = slices.DeleteFunc(slices.Clone(h.Restricted), func(key string) bool {
				return !strings.HasPrefix(key, r.Path+"/")
			})
		} else if r.Kind == "get" && m.increment != nil {
			rows, e = w.Parent(ctx, h.Members, r.Path)
			reply.Restricted = nil
		} else {
			rows, e = w.List(ctx, h.Members)
		}
		if e != nil {
			return e
		}
		reply.Members = rows
		if r.Kind == "get" {
			reply.Data, err = w.Read(ctx, rows[r.Path])
			if m.increment != nil {
				reply.Members = probe.Catalog{r.Path: rows[r.Path]}
			}
			if err != nil {
				return err
			}
		} else if r.Kind == "list" || r.Kind == "inspect" {
			if r.Kind == "list" {
				reply.Retired = h.Retired
			}
			for _, v := range rows {
				if !v.Dir && w.Stat(ctx, v) != nil {
					return errors.New("list-info")
				}
			}
		} else if r.Prior != nil && w.Stat(ctx, *r.Prior) != nil {
			return errors.New("prior-changed")
		}
	}
	if write {
		if j.reserve(r) != nil || j.mark("dispatch") != nil {
			return candidateDenied
		}
		accepted, err := w.Send(ctx, r)
		if err != nil {
			return err
		}
		if !accepted {
			if !h.Initialized {
				return errors.New("review-root")
			}
			unchanged, e := w.List(ctx, h.Members)
			if e != nil || !maps.Equal(unchanged, h.Members) || j.mark("refused") != nil {
				return errors.New("review-refusal")
			}
			return json.NewEncoder(os.Stdout).Encode(libraryReply{State: "refused", ID: r.ID})
		}
		if j.mark("answered") != nil {
			return candidateDenied
		}
		h = j.head
	}
	if pending || write || reconcile {
		expected := maps.Clone(h.Members)
		if h.Intent.Kind != "initialize" && h.State != "confirmed" && h.State != "restricted" {
			expected[h.Intent.Path] = h.Target
		}
		rows, err := w.List(ctx, expected)
		if err != nil {
			return err
		}
		if isolate {
			// Never turn a content denial into a successful upload.
			// An independent metadata observation and a durable positive POST
			// receipt permit only permanent exclusion from the working set.
			if w.Stat(ctx, rows[h.Intent.Path]) != nil {
				return candidateDenied
			}
			if h.State != "restricted" {
				next := h
				next.State = "restricted"
				next.Restricted = append(slices.Clone(h.Restricted), h.Intent.Path)
				next.Members = rows
				if j.append(next) != nil {
					return candidateDenied
				}
			}
			reply.State = "restricted"
			reply.Restricted = j.head.Restricted
			reply.Members = rows
			reply.Remaining = m.maxRequests() - m.count
			reply.OpenObjects = 100 - int(j.head.Budget.Objects)
			reply.ChangesLeft = m.maxChanges() - j.head.Changes
			return json.NewEncoder(os.Stdout).Encode(reply)
		}
		if !h.Target.Dir {
			current := rows[h.Intent.Path]
			data, e := w.Read(ctx, current)
			if e != nil {
				return e
			}
			if probe.Hash(data) != h.Intent.SHA256 {
				return errors.New("readback")
			}
		}
		if h.State == "dispatch" {
			return errors.New("matches-without-receipt")
		}
		if h.State == "answered" {
			next := h
			next.State = "confirmed"
			next.Initialized = true
			next.Members = rows
			if j.append(next) != nil {
				return candidateDenied
			}
		}
		reply.State = "confirmed"
		reply.Members = rows
	}
	reply.Remaining = m.maxRequests() - m.count
	reply.OpenObjects = 100 - int(j.head.Budget.Objects)
	reply.ChangesLeft = m.maxChanges() - j.head.Changes
	return json.NewEncoder(os.Stdout).Encode(reply)
}
