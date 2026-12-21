package reservation

import (
	"errors"
	"testing"
)

func TestSmallExperimentRefusesProductionBudgetAndReplay(t *testing.T) {
	r, a, _ := setup(t)
	sends := 0
	send := func(permit, []byte) error { sends++; return errors.New("lost reply") }
	x := smallExperiment{r.Gate, hash("protected"), "protected"}
	run := func(g smallExperiment) error {
		return g.dispatch(r.Permit, r.Grant, r.Observation, r.Proof, r.Body, send)
	}
	for _, change := range []func(*smallExperiment){
		func(y *smallExperiment) { y.ProtectedAccount = Digest{} },
		func(y *smallExperiment) { y.ProtectedAccount = r.Permit.Scope.Account },
		func(y *smallExperiment) { y.ProtectedMount = r.Permit.Scope.Mount },
		func(y *smallExperiment) { y.Gate.MaxOperations = 101 },
	} {
		y := x
		change(&y)
		if run(y) == nil || sends != 0 {
			t.Fatal("scope bypass")
		}
	}
	if run(x) == nil || sends != 1 {
		t.Fatal("lost reply")
	}
	reopened := x
	if run(reopened) == nil || sends != 1 {
		t.Fatal("replay")
	}
	state, _, err := x.Gate.head(Digest{})
	if err != nil || state.Pending.Binding != hash(r.Permit) || state.Total.Uploaded != 3 || state.Total.Displaced != 3 {
		t.Fatal("missing charge")
	}
	if r.settle(a, r.final(t, "applied")) != nil || run(x) == nil || sends != 1 {
		t.Fatal("settled replay")
	}
}

func TestSmallExperimentChargesBeforeSending(t *testing.T) {
	for _, change := range []func(*Budget){
		func(b *Budget) { b.Uploaded = (128 << 20) - 2 },
		func(b *Budget) { b.Displaced = (16 << 20) - 2 },
		func(b *Budget) { b.Bytes = (16 << 20) + 1 },
		func(b *Budget) { b.Objects = 21 },
	} {
		r, a, g := setup(t)
		change(&g.Total)
		r.Gate.Journal, r.Gate.Witness = t.TempDir(), t.TempDir()
		if appendRecord(r.Gate.Journal, 0, g) != nil || appendRecord(r.Gate.Witness, 0, g) != nil {
			t.Fatal("setup")
		}
		r.Gate.Genesis = hash(g)
		r.Permit.Previous = hash(g)
		r.Observation.Head = hash(g)
		a.sign(&r)
		gate := smallExperiment{r.Gate, hash("protected"), "protected"}
		if gate.dispatch(r.Permit, r.Grant, r.Observation, r.Proof, r.Body, func(permit, []byte) error { t.Fatal("budget bypass"); return nil }) == nil {
			t.Fatal("reservation")
		}
		if _, n, err := gate.Gate.head(Digest{}); err != nil || n != 1 {
			t.Fatal("changed journal")
		}
	}
}
