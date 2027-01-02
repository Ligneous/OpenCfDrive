//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import probe "example.org/koofrcontract/internal/writeprobe"

// Account, mounts, detail, shared, one list, isolated member metadata,
// candidate metadata, one known body and a second candidate metadata check.
func observationLimit35(n int) int {
	if n == 8 {
		return 37
	}
	return 16384
}
func reserveObservation35(m *meter22) error {
	if m == nil || m.extension == nil || m.increment == nil || m.valid == nil || m.pending != 0 || m.count > m.maxRequests()-509 {
		return candidateDenied
	}
	for i := 1; i <= 9; i++ {
		limit := observationLimit35(i)
		if m.reserve(int64(limit)) != nil || m.append(-2) != nil || !m.consume(limit) {
			return candidateDenied
		}
	}
	return nil
}

type readResult35 struct {
	Calls, Recorded, Received, Content, Lane int
	Observed                                 bool
}

func (r *readResult35) install(c *probe.Config, valid func() bool) {
	c.Reserve = func(n int64) error {
		if !valid() || r.Calls != r.Recorded || r.Calls >= 9 || n != int64(observationLimit35(r.Calls+1)) {
			return candidateDenied
		}
		r.Calls++
		return nil
	}
	c.Record = func(n int64) error {
		if !valid() || r.Calls != r.Recorded+1 || n < 0 || n > int64(observationLimit35(r.Calls)) {
			return candidateDenied
		}
		r.Recorded++
		r.Received += int(n)
		if r.Calls == 8 {
			r.Content = int(n)
		}
		return nil
	}
}
func (r readResult35) valid() bool {
	return r.Observed && r.Calls == 9 && r.Recorded == 9 && r.Received >= 36 && r.Received <= 8*16384+37 && r.Content == 36 && (r.Lane == 0 || r.Lane == 1)
}
