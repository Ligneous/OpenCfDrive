//go:build windows && writelab && managed33 && !source35 && !metadata28 && !delegate29 && !held28 && !follow35

package main

import "context"

func (a service33) entry(ctx context.Context) uint32 { return a.run(ctx) }

func main() { serviceMain35() }
