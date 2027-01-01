//go:build windows && writelab && managed33 && routeprobe35 && !metadata28 && !delegate29 && !held28

package main

import (
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"net"
	"net/netip"
	"time"

	"golang.org/x/sys/windows"
)

// Available only on the disposable runner. No HTTP, secrets, or application
// payloads. A timeout or an unreachable host is never evidence of a block.
func init() { routeProbe35 = checkRoute35 }

func checkRoute35(ctx context.Context, issuer bool, raw []byte) uint32 {
	var p struct{ Destination, Control, Mode string }
	if json.Unmarshal(raw, &p) != nil || p.Mode != "HostedHandshake" {
		return 61
	}
	ctx, cancel := context.WithTimeout(ctx, 20*time.Second)
	defer cancel()
	known := func(host, ip string) bool {
		addr, err := netip.ParseAddr(ip)
		if err != nil || !addr.Is4() || !addr.IsGlobalUnicast() || addr.IsPrivate() {
			return false
		}
		answers, err := net.DefaultResolver.LookupNetIP(ctx, "ip4", host)
		for _, a := range answers {
			if err == nil && a.Unmap() == addr {
				return true
			}
		}
		return false
	}
	if p.Destination == p.Control || !known("github.com", p.Destination) || !known("api.github.com", p.Control) {
		return 62
	}
	dial := net.Dialer{Timeout: 5 * time.Second}
	denied := func(ip, port string) bool {
		c, e := dial.DialContext(ctx, "tcp4", net.JoinHostPort(ip, port))
		if c != nil {
			c.Close()
		}
		return errors.Is(e, windows.WSAEACCES)
	}
	if issuer {
		if !denied(p.Destination, "443") {
			return 63
		}
		return 0
	}
	if !denied(p.Control, "443") {
		return 64
	}
	if !denied(p.Destination, "80") {
		return 65
	}
	conn, e := dial.DialContext(ctx, "tcp4", net.JoinHostPort(p.Destination, "443"))
	if e != nil {
		return 66
	}
	defer conn.Close()
	client := tls.Client(conn, &tls.Config{ServerName: "github.com", MinVersion: tls.VersionTLS12})
	if client.HandshakeContext(ctx) != nil || len(client.ConnectionState().VerifiedChains) == 0 {
		return 67
	}
	return 0
}
