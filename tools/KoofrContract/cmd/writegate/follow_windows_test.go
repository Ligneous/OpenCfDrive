//go:build windows && writelab && managed33 && recovery35 && follow35 && hosted33 && !routeprobe35 && !source35 && !metadata28 && !delegate29 && !held28

package main

import (
	"crypto/sha256"
	"encoding/json"
	probe "example.org/koofrcontract/internal/writeprobe"
	"fmt"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestReceiptIsolation35(t *testing.T) {
	t.Setenv("COLLISION33", "yes")
	peer := httptest.NewTLSServer(nil)
	defer peer.Close()
	var b binding33
	if json.Unmarshal(serviceRequest33(t, peer.Listener.Addr().String(), peer.Certificate().Raw), &b) != nil {
		t.Fatal("bind")
	}
	pair, _ := b.pair()
	for _, tamper := range []bool{false, true} {
		a := service33{base: t.TempDir(), issuer: true}
		for _, dir := range []string{"Authority", "Import"} {
			if os.Mkdir(filepath.Join(a.base, dir), 0700) != nil {
				t.Fatal("dir")
			}
		}
		p := handoff34{Changes: 7, Before: cursor34{Requests: 32, Tip: digest("a")}, After: cursor34{Requests: 64, Tip: digest("b")}}
		result := collisionResult{Reservation: recoveryReservation{First: 32, Before: p.Before.Tip, After: p.After.Tip, Changes: 7, Slots: 32}, Calls: 14, State: "unknown", Sent: true, Status: [2]int{200, 400}, Winner: -1}
		save := func(name string, v any) {
			raw, _ := json.Marshal(v)
			if create(filepath.Join(a.base, "Import", name), raw) != nil {
				t.Fatal("file")
			}
		}
		save("result", result)
		for i, s := range []string{fmt.Sprintf("{\"name\":%q,\"hash\":%q,\"size\":36}", pair[0].Path, pair[0].Target().MD5), "{\"error\":\"File already exists\",\"description\":\"redacted fixture\"}"} {
			sealed, e := protectLab(append([]byte{1}, s...), receiptPurpose+b.Held.Challenge+pair[i].ID, true)
			if e != nil {
				t.Fatal("seal")
			}
			if tamper && i == 1 {
				sealed[len(sealed)-1] ^= 1
			}
			save(fmt.Sprintf("body-%d", i), protectedReply{probe.PostEvidence{Code: result.Status[i], Complete: true, Bytes: len(s), Body: sha256.Sum256([]byte(s))}, sealed})
		}
		code := a.decodeReceipts35(b, p)
		raw, e := os.ReadFile(filepath.Join(a.base, "Authority", "receipt-summary"))
		if tamper {
			if code == 0 || !os.IsNotExist(e) {
				t.Fatal("tamper")
			}
			continue
		}
		var summary receiptSummary35
		if code != 0 || e != nil || json.Unmarshal(raw, &summary) != nil || summary.Codes != result.Status ||
			summary.Description != [2]string{"metadata-match", "exists-text"} || strings.Contains(string(raw), "redacted") ||
			strings.Contains(string(raw), pair[0].Path) {
			t.Fatalf("summary code %d", code)
		}
	}
}
