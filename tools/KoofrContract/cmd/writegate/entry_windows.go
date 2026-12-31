//go:build windows && writelab && !managed33

package main

import (
	"errors"
	"fmt"
	"os"
	"runtime/debug"
)

func main() {
	debug.SetTraceback("none")
	defer func() {
		if recover() != nil {
			fmt.Println("stopped; reconcile")
			os.Exit(1)
		}
	}()
	if len(os.Args) != 2 {
		fmt.Println("locked")
		os.Exit(2)
	}
	if err := run(os.Args[1]); err != nil {
		// Only the observer's closed diagnostic vocabulary may be printed.
		if !observationBuild && !errors.Is(err, candidateDenied) {
			fmt.Println("stopped; reconcile before any further request", err.Error())
		} else {
			fmt.Println("stopped; reconcile before any further request")
		}
		os.Exit(1)
	}
}
