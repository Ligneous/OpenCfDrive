//go:build metaread

package main

import (
	"context"
	"os"
	"strings"
	"time"
)

func automated(args []string) outcome {
	ctx, cancel := context.WithTimeout(context.Background(), 60*time.Second)
	defer cancel()
	if len(args) == 0 {
		g := grant{scope{"sample", "native", "/ocfd-lab-" + strings.Repeat("a", 32)}, "fixture.invalid", "sample"}
		return readMetadata(ctx, g, &offlineMetadata{})
	}
	if len(args) != 1 || args[0] != "--authorized-metadata" {
		return blank()
	}
	image := pinnedImage()
	if image == "" {
		return blank()
	}
	g, ok := parseGrant(os.Stdin, image)
	if !ok {
		return blank()
	}
	tr := transport()
	defer tr.CloseIdleConnections()
	return readMetadata(ctx, g, tr)
}

func main() {
	o := blank()
	defer func() {
		if recover() != nil {
			o = blank()
		}
		o.print(os.Stdout)
		if o.result != "ok" {
			os.Exit(1)
		}
	}()
	o = automated(os.Args[1:])
}
