//go:build windows && writelab

package main

import (
	"encoding/json"
	"fmt"
	"net/netip"
	"path/filepath"
	"regexp"
	"strings"

	"example.org/koofrcontract/internal/reservation"
)

// Export only the already approved observation scope. Never carry a password
// across Windows identities. Each delegated slot is charged at its maximum,
// even when the issuer, installation or service later fails.
type allocation struct {
	Binding, Package, LocalRoot, VolumeId, ReaderSid, Address string
	Start, Limit                                              int
}
type delegation struct {
	Binding, Package, LocalRoot, VolumeId, ReaderSid, Account, Email, Mount, Root, Anchor string
	Addresses, Restricted                                                                 []string
	Limit, Remaining                                                                      int
	Until                                                                                 int64
}

func (p allocation) allowed(a observationGrant, m *meter22) bool {
	ip, err := netip.ParseAddr(p.Address)
	return err == nil && ip.Is4() && ip.IsGlobalUnicast() && !ip.IsPrivate() &&
		validOperation(p.Binding) && p.Binding != a.Binding && regexp.MustCompile("^[A-F0-9]{64}$").MatchString(p.Package) &&
		regexp.MustCompile("^S-1-5-21-[0-9-]{7,80}$").MatchString(p.ReaderSid) &&
		filepath.IsAbs(p.LocalRoot) && filepath.Clean(p.LocalRoot) == p.LocalRoot && len(filepath.VolumeName(p.LocalRoot)) == 2 &&
		regexp.MustCompile("^[0-9A-F]{8}-[0-9A-F]{16}$").MatchString(p.VolumeId) &&
		p.Start == m.count && p.Limit >= 1 && p.Limit <= 480 && p.Limit <= a.Start+a.Limit-m.count &&
		m.maxRequests()-m.count-p.Limit >= 500 && m.total+p.Limit*16384 <= m.maxTotal()
}

func allocate(dir string, a observationGrant, prior reservation.Extension, m *meter22, restricted []string) error {
	input, e := readLabFile(filepath.Join(dir, "allocate.dpapi"), 8192)
	if e != nil {
		return candidateDenied
	}
	raw, e := unseal(input)
	var p allocation
	if e != nil || json.Unmarshal(raw, &p) != nil || !p.allowed(a, m) || !m.valid() {
		return candidateDenied
	}
	result := delegation{
		Binding: p.Binding, Package: p.Package, LocalRoot: p.LocalRoot, VolumeId: p.VolumeId, ReaderSid: p.ReaderSid,
		Account: fmt.Sprintf("%X", prior.Empty.Account), Email: prior.Candidate.Email, Mount: prior.Empty.Mount,
		Root: prior.Candidate.Root + "/library23/" + a.Folder, Addresses: []string{p.Address}, Restricted: []string{},
		Until: a.Until, Limit: p.Limit, Remaining: m.maxRequests() - m.count - p.Limit,
	}
	for _, k := range restricted {
		if rel, ok := strings.CutPrefix(k, a.Folder+"/"); ok {
			result.Restricted = append(result.Restricted, rel)
		}
	}
	if create(filepath.Join(filepath.Dir(m.dir), "allocation-"+p.Binding+".dpapi"), input) != nil {
		return candidateDenied
	}
	for i := 0; i < p.Limit; i++ {
		if m.reserve(16384) != nil || m.append(-2) != nil || !m.consume(16384) {
			return candidateDenied
		}
	}
	result.Anchor = fmt.Sprintf("%X", m.parent)
	data, err := json.Marshal(result)
	if err != nil {
		return candidateDenied
	}
	return create(filepath.Join(dir, "grant.json"), data)
}
