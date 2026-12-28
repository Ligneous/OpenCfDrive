//go:build !writelab

package writeprobe

// The default build has no library mutation or retirement authority.
// Only the original single marker may reach the common identity checks.
type Retirement struct{}

func (p probe) afterMarkerRetention(object, string, int64) bool { return false }

func retainedMarker(rows []object, _, _ string, records []Retirement) (object, bool) {
	if len(records) != 0 || len(rows) != 1 {
		return nil, false
	}
	return rows[0], true
}
