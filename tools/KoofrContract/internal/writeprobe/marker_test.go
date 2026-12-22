package writeprobe

import (
	"crypto/md5"
	"fmt"
	"strings"
	"testing"
)

func TestMarkerProof(t *testing.T) {
	c := candidate()
	c.scheduled = true
	for _, fault := range []string{"", "duplicate", "extra", "changed", "trash", "foreign", "alias", "omission"} {
		t.Run("marker-"+fault, func(t *testing.T) {
			steps := replies(3)
			for i := range steps {
				steps[i].body = strings.ReplaceAll(strings.ReplaceAll(steps[i].body, fmt.Sprintf("%x", md5.Sum([]byte("fixture-a"))), fmt.Sprintf("%x", md5.Sum([]byte("fixture-c")))), "fixture-a", "fixture-c")
			}
			c.marker = &Deletion{State: 1}
			row := fmt.Sprintf(`{"name":"marker","type":"file","modified":2,"size":9,"hash":"%x"}`, md5.Sum([]byte("discard-1")))
			steps[7].body = strings.Replace(steps[7].body, "[", "["+row+",", 1)
			steps[11].body = steps[7].body
			side := reply{strings.Replace(info, "original", "marker", 1), row}
			limit := 15
			steps = append(steps[:8:8], append([]reply{side, {strings.Replace(content, "original", "marker", 1), "discard-1"}, side}, steps[8:]...)...)
			switch fault {
			case "duplicate", "extra":
				steps[7].body = strings.Replace(steps[7].body, "[", "["+row+",", 1)
				limit = 8
			case "changed":
				steps[10].body = strings.Replace(row, "modified\":2", "modified\":4", 1)
				limit = 11
			case "alias":
				steps[8].body = strings.Replace(row, "{", "{\"path\":\"/other\",", 1)
				limit = 9
			case "omission":
				steps[14].body = emptyList
			case "trash", "foreign":
				c.marker.State = 2
				steps = append(steps[:8:8], steps[11:]...)
				steps[7].body = replies(3)[7].body
				steps[7].body = strings.Replace(steps[7].body, fmt.Sprintf("%x", md5.Sum([]byte("fixture-a"))), fmt.Sprintf("%x", md5.Sum([]byte("fixture-c"))), 1)
				steps[11].body = steps[7].body
				steps[4].body = `{"files":[{"mountId":"lab","path":"` + lab + `/check/marker","name":"marker","size":9,"deleted":3,"type":"file"}],"pageInfo":{},"mounts":{"lab":{}},"retentionDays":1}`
				limit = 12
				if fault == "foreign" {
					steps[4].body = strings.Replace(steps[4].body, "lab", "other", 1)
					limit = 5
				}
			}
			simulate(t, c, 3, expected, "lab", steps, fault == "" || fault == "trash", limit)
		})
	}
}
