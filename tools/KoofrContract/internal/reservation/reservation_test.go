package reservation

import (
	"crypto/sha256"
	"io"
	"math"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func fixture() (Plan, record) {
	return Plan{hash("nonce"), hash("scope"), hash("version"), sha256.Sum256([]byte("new")), "replace",
		"/ocfd-lab-" + strings.Repeat("a", 32) + "/check/original", 3, 3, 100}, record{Total: Budget{1, 3, 0, 0, 100}}
}

func TestBudgetAndExactBodyBeforeDispatch(t *testing.T) {
	p, g := fixture()
	for _, edit := range []func(*Budget){
		func(b *Budget) { b.Objects = maxObjects + 1 },
		func(b *Budget) { b.Bytes = scopeLimit + 1 },
		func(b *Budget) { b.Uploaded = uploads - 2 },
		func(b *Budget) { b.Displaced = displaced - 2 },
		func(b *Budget) { b.Uploaded = math.MaxInt64 },
		func(b *Budget) { b.Headroom = 0 },
		func(b *Budget) { b.Headroom = 3 },
	} {
		b := g.Total
		edit(&b)
		if _, e := charge(p, b, []byte("new")); e == nil {
			t.Fatal("unsafe budget")
		}
	}
	dir := t.TempDir()
	if appendRecord(dir, 0, g) != nil {
		t.Fatal("setup")
	}
	var sent int
	send := func(q Plan, b string, now int64) {
		if Reserve(dir, hash(g), p, q, []byte(b), time.Unix(now, 0)) == nil {
			sent++
		}
	}
	send(p, "NEW", 1)
	send(p, "new", 100)
	for _, edit := range []func(*Plan){
		func(q *Plan) { q.Target += "-renamed" },
		func(q *Plan) { q.After = fileLimit + 1 },
		func(q *Plan) { q.Version = hash("replaced") },
		func(q *Plan) { q.Binding = hash("changed") },
		func(q *Plan) { q.Operation = "move" },
	} {
		q := p
		edit(&q)
		send(q, "new", 1)
	}
	for _, bad := range []string{"move", "copy", "purge"} {
		x := p
		x.Operation = bad
		if _, err := charge(x, g.Total, []byte("new")); err == nil {
			t.Fatal("unknown action")
		}
	}
	x := p
	x.Before = fileLimit + 1
	if _, err := charge(x, Budget{1, scopeLimit, 0, 0, scopeLimit}, []byte("new")); err == nil {
		t.Fatal("large file")
	}
	if sent != 0 {
		t.Fatal("dispatched before checks")
	}
}

func TestCrashAndReplay(t *testing.T) {
	p, g := fixture()
	// Only the parent test supplies a fresh temporary directory by anonymous pipe.
	if len(os.Args) > 1 && os.Args[len(os.Args)-1] == "--reserve-fixture" {
		var dir string
		data, err := io.ReadAll(io.LimitReader(os.Stdin, 4096))
		if err != nil {
			os.Exit(6)
		}
		dir = string(data)
		if Reserve(dir, hash(g), p, p, []byte("new"), time.Unix(1, 0)) != nil {
			os.Exit(7)
		}
		os.Exit(8)
	}
	dir := t.TempDir()
	if appendRecord(dir, 0, g) != nil {
		t.Fatal("setup")
	}
	exe, err := os.Executable()
	if err != nil {
		t.Fatal(err)
	}
	results := make(chan int, 2)
	for i := 0; i < 2; i++ {
		go func() {
			cmd := exec.Command(exe, "-test.run=^TestCrashAndReplay$", "--", "--reserve-fixture")
			cmd.Stdin = strings.NewReader(dir)
			_ = cmd.Run()
			if cmd.ProcessState == nil {
				results <- 0
				return
			}
			results <- cmd.ProcessState.ExitCode()
		}()
	}
	a, b := <-results, <-results
	if !(a == 8 && b == 7 || a == 7 && b == 8) {
		t.Fatalf("expected exactly one reservation %d %d", a, b)
	}
	block := func(q Plan) {
		if Reserve(dir, hash(g), q, q, []byte("new"), time.Unix(1, 0)) == nil {
			t.Fatal("unexpected replay")
		}
	}
	block(p)
	q := p
	q.Nonce = hash("other")
	block(q)
	result := Result{hash(p), hash("tree"), hash("extra sibling"), true, true}
	if Settle(dir, hash(g), result) == nil {
		t.Fatal("unexpected name")
	}
	result.ObservedTree = result.ExpectedTree
	result.Final = false
	if Settle(dir, hash(g), result) == nil {
		t.Fatal("uncertain")
	}
	result.Final = true
	if Settle(dir, hash(g), result) != nil {
		t.Fatal("verified disposition")
	}
	block(p)
	state, _, err := load(dir, hash(g), Digest{})
	if err != nil || state.Total.Displaced != 3 || state.Total.Uploaded != 3 {
		t.Fatal("lost cumulative charges")
	}
	if err := os.WriteFile(filepath.Join(dir, "00003.json"), []byte("{"), 0600); err != nil {
		t.Fatal(err)
	}
	block(q)
}
