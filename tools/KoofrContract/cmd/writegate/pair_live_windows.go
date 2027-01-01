//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"encoding/json"
	"fmt"
	"net/mail"
	"net/netip"
	"strings"
)

// Both binaries are inert without a separately reviewed hash of the complete
// canonical request, including the incident, two contents and exact destination.
var approvedPair35 string

func (b binding33) live35() bool {
	// Only the activation timestamp is assigned at the irreversible cut.
	// Both journals and the installed policy bind the stamped hash.
	b.Issued = 0
	if !liveBuild35 || !validDigest34(approvedPair35) || fmt.Sprintf("%x", digest(b)) != approvedPair35 {
		return false
	}
	addr, err := netip.ParseAddrPort(b.Address)
	ip := addr.Addr()
	if err != nil || addr.Port() != 443 || !ip.Is4() || !ip.IsGlobalUnicast() || ip.IsPrivate() || len(b.Certificate) != 0 {
		return false
	}
	for _, cidr := range []string{"100.64.0.0/10", "192.0.0.0/24", "192.0.2.0/24", "198.51.100.0/24", "203.0.113.0/24", "240.0.0.0/4"} {
		if netip.MustParsePrefix(cidr).Contains(ip) {
			return false
		}
	}
	if b.Tunnel != netip.MustParsePrefix("198.18.0.0/15").Contains(ip) || !validDigest34(b.ServerKey) {
		return false
	}
	account, e := mail.ParseAddress(b.Email)
	_, ok := b.pair()
	return ok && e == nil && account.Address == b.Email && !strings.ContainsAny(b.Email, ":\r\n") && b.Email != "test@example.invalid" &&
		b.ExcludedAccount != ([32]byte{}) && b.ExcludedAccount != b.Account && excludedMount.MatchString(b.ExcludedMount) && b.ExcludedMount != b.Mount &&
		b.Account != ([32]byte{}) && b.Mount != "fixture" && excludedMount.MatchString(b.Mount) && candidateRoot.MatchString(b.Root) && validOperation(b.Held.Challenge)
}
func (b binding33) routeMatches35(raw []byte) bool {
	var r struct {
		Destination, Transport, Mode, ServerKey string
		Tunnel                                  bool
		Port                                    int
	}
	return json.Unmarshal(raw, &r) == nil && r.ServerKey == b.ServerKey && r.Tunnel == b.Tunnel && r.Mode == "Recovery" && r.Transport == "tcp4" && r.Port == 443 && r.Destination+":443" == b.Address
}
