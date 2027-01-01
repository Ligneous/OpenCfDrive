//go:build windows && writelab && managed33 && !metadata28 && !delegate29 && !held28

package main

import (
	"context"
	"fmt"
	"golang.org/x/sys/windows"
	"os"
	"path/filepath"
	"time"
)

// Released by the installation controller for one SCM process. Rolling back
// the issuer directory cannot grant a subsequent process this start time.
func (a service33) launch34(ctx context.Context, policy [32]byte) bool {
	var birth, exit, kernel, user windows.Filetime
	if !a.issuer || windows.GetProcessTimes(windows.CurrentProcess(), &birth, &exit, &kernel, &user) != nil {
		return false
	}
	want := fmt.Sprintf("%x/%d/%d", policy, os.Getpid(), uint64(birth.HighDateTime)<<32|uint64(birth.LowDateTime))
	file := filepath.Join(a.base, "launch")
	for missingRecord(file) {
		select {
		case <-ctx.Done():
			return false
		case <-time.After(40 * time.Millisecond):
		}
	}
	got, e := readLabFile(file, 192)
	return e == nil && string(got) == want
}
