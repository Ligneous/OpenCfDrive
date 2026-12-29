//go:build writelab

package writeprobe

import (
	"net/http"
	"testing"
)

func TestInspectionTransport(t *testing.T) {
	calls := 0
	tpt := inspectionTransport{libraryTransport(func(*http.Request) (*http.Response, error) {
		calls++
		return &http.Response{StatusCode: 200}, nil
	}), "m", "/lab", "docs"}
	base := "https://app.koofr.net"
	list := "/api/v2/mounts/m/files/list?path=%2Flab%2Fdocs"
	for _, route := range []string{list, list + "%2Fsub", "/api/v2/mounts/m", "/api/v2/user"} {
		r, _ := http.NewRequest("GET", base+route, nil)
		if _, err := tpt.RoundTrip(r); err != nil {
			t.Fatal("metadata refused")
		}
	}
	for _, route := range []string{list + "2", list + "%2F..", list + "%252Fescape", list + "&path=other",
		"/api/v2.1/trash", "/api/v2/mounts/other", "/api/v2/mounts/m/files/get?path=%2Flab%2Fdocs",
		"/content/api/v2/mounts/m/files/get?path=%2Flab%2Fdocs", "/api/v2/user?email=other"} {
		r, _ := http.NewRequest("GET", base+route, nil)
		if _, err := tpt.RoundTrip(r); err == nil {
			t.Fatal("unexpected route")
		}
	}
	for _, method := range []string{"PUT", "POST", "PATCH", "DELETE"} {
		r, _ := http.NewRequest(method, base+list, nil)
		if _, err := tpt.RoundTrip(r); err == nil {
			t.Fatal("unexpected method")
		}
	}
	r, _ := http.NewRequest("GET", "https://example.invalid"+list, nil)
	if _, err := tpt.RoundTrip(r); err == nil || calls != 4 {
		t.Fatal("unexpected dispatch")
	}
}
