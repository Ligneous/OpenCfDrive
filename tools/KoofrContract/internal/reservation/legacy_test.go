package reservation

import "time"

// Preserve legacy single-ledger tests without exposing their API in builds.
// An immutable, externally provisioned genesis binds one independent ledger.
// The trusted issuer supplies the expected plan separately from the wire intent.
// A partial record, unknown acknowledgement or competing writer fails closed.
func Reserve(dir string, genesis Digest, approved, actual Plan, body []byte, now time.Time) error {
	if actual != approved || now.Unix() >= approved.Expiry {
		return denied
	}
	state, next, err := load(dir, genesis, approved.Nonce)
	if err != nil || state.Pending != (Plan{}) {
		return denied
	}
	total, err := charge(approved, state.Total, body)
	if err != nil {
		return err
	}
	return appendRecord(dir, next, record{Previous: hash(state), Pending: approved, Total: total})
}

// Require an independent exact before/after comparison of all registered
// objects, a final outcome and a retention check. A timeout is never final.
type Result struct {
	Plan, ExpectedTree, ObservedTree Digest
	Final, RetentionChecked          bool
}

func Settle(dir string, genesis Digest, result Result) error {
	state, next, err := load(dir, genesis, Digest{})
	if err != nil || state.Pending == (Plan{}) || hash(state.Pending) != result.Plan || !result.Final || !result.RetentionChecked ||
		result.Plan == (Digest{}) || result.ExpectedTree == (Digest{}) || result.ObservedTree != result.ExpectedTree {
		return denied
	}
	return appendRecord(dir, next, record{Previous: hash(state), Total: state.Total, Settled: result.Plan})
}
