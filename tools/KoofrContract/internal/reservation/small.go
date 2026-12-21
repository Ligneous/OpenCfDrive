package reservation

// smallExperiment is intentionally private and transport-free. It can restrict
// the existing signed conditional experiment, never grant a new operation.
type smallExperiment struct {
	Gate             broker
	ProtectedAccount Digest
	ProtectedMount   string
}

func (x smallExperiment) dispatch(p permit, grant []byte, o observation, proof, body []byte, send func(permit, []byte) error) error {
	b := x.Gate
	if x.ProtectedAccount == (Digest{}) || !mountID.MatchString(x.ProtectedMount) ||
		b.Scope.Account == x.ProtectedAccount || b.Scope.Mount == x.ProtectedMount ||
		b.MaxOperations < 1 || b.MaxOperations > 100 || !b.verify(p, grant, o, proof) ||
		p.Bytes < 0 || p.Bytes > 4<<20 || p.Old.Bytes < 0 || p.Old.Bytes > 4<<20 {
		return denied
	}
	state, _, err := b.head(p.Nonce)
	if err != nil || hash(state) != p.Previous {
		return denied
	}
	// dispatch independently rechecks this signed head before reserving.
	budget := state.Total
	if budget.Objects > 20 || budget.Bytes > (16<<20)-max(int64(0), p.Bytes-p.Old.Bytes) ||
		budget.Uploaded > (128<<20)-p.Bytes || budget.Displaced > (16<<20)-p.Old.Bytes {
		return denied
	}
	return b.dispatch(p, grant, o, proof, body, send)
}
