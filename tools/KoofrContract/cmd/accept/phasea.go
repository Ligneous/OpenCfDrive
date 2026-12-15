//go:build phasea

package main

import (
	sdk "github.com/koofr/go-koofrclient"
	"io"
)

func allowed(s scope) bool                        { return s.action == "read" }
func authorized(s scope, next func() string) bool { return allowed(s) && next() == "READ "+s.seal() }

func conditional(*sdk.KoofrClient, scope, string, string, map[string]string, *audit, []sdk.FileInfo, io.Writer) error {
	return stopped
}
