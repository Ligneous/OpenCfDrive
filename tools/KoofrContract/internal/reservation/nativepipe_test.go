//go:build nativepipe

package reservation

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"fmt"
	"io"
	"os"
	"testing"
)

// Test-only authority. Neither the signing keys, the signed evidence, the
// pre-bound scope nor the locations of the journals cross the pipe.
func TestPropose(t *testing.T)     { pipe(t, false) }
func TestLostReceipt(t *testing.T) { pipe(t, true) }

func pipe(t *testing.T, lose bool) {
	req, authority, _ := setup(t)
	p := req.Permit
	// One opaque reference to an already issued permit, not a caller-chosen
	// account, mount, URL, deadline or budget. The only payload is synthetic.
	ref := fmt.Sprintf("%x", sha256.Sum256(req.Grant))
	fmt.Println(ref)
	frame, err := io.ReadAll(io.LimitReader(os.Stdin, 513))
	want := fmt.Sprintf("v1|%s|POST|replace|original|%s|%d|%d|%x|%s",
		ref, p.Old.MD5, p.Old.Bytes, p.Old.Modified, p.Body, base64.StdEncoding.EncodeToString(req.Body))
	calls := 0
	send := func(actual permit, body []byte) error {
		calls++
		tip, _, err := req.Gate.head(Digest{})
		if err != nil || tip.Pending.Binding != hash(p) || actual != p || !bytes.Equal(body, req.Body) ||
			tip.Total.Uploaded != p.Bytes || tip.Total.Displaced != p.Old.Bytes {
			t.Fatal("dispatch without reservation")
		}
		if lose {
			return io.ErrUnexpectedEOF
		}
		return nil
	}
	// Compare one exact canonical frame. Duplicate fields, extra commands,
	// encodings, malformed suffixes and oversized inputs cannot dispatch.
	if err != nil || len(frame) > 512 || !bytes.Equal(frame, []byte(want)) {
		tip, _, e := req.Gate.head(Digest{})
		if e != nil || hash(tip) != req.Gate.Genesis || calls != 0 {
			t.Fatal("unexpected consumption")
		}
		fmt.Println("refused 0")
		return
	}
	err = req.dispatch(send)
	if (err != nil) != lose || calls != 1 {
		t.Fatal("invalid first dispatch")
	}
	if lose {
		// Simulate a dropped receipt. Independent finality is unavailable.
		tip, _, e := req.Gate.head(Digest{})
		if e != nil || tip.Pending.Nonce != p.Nonce || req.dispatch(send) == nil || calls != 1 {
			t.Fatal("lost pending operation")
		}
		return
	}
	if req.settle(authority, req.final(t, "applied")) != nil || req.dispatch(send) == nil || calls != 1 {
		t.Fatal("invalid settlement or replay")
	}
	fmt.Println("observed 1")
}
