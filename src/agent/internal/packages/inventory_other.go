//go:build !linux && !windows

package packages

import (
	"context"
	"time"
)

// collectOsInventory is the Tier 1 inventory collector for platforms without
// a dedicated implementation (currently everything except Linux/Windows): it
// returns a minimal snapshot with an explanatory warning so the upload
// pipeline and API contract stay exercised without pretending to have data.
func collectOsInventory(_ context.Context) (*OsInventorySnapshot, error) {
	return &OsInventorySnapshot{
		CollectedAt: time.Now().UTC(),
		OsDistro:    "unknown",
		Sources:     []string{},
		Packages:    []InstalledPackage{},
		Warnings:    []string{"no Tier 1 inventory collector for this platform"},
	}, nil
}
