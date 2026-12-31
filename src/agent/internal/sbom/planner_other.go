//go:build !windows

package sbom

import (
	"errors"
)

// defaultListFixedDrives is a no-op on non-Windows platforms: only Linux is
// supported alongside Windows for chunked SBOM collection, and Linux chunking
// plans against '/' directly (no drive enumeration). The planner falls back
// to %SystemDrive% when this returns an error.
func defaultListFixedDrives() ([]string, error) {
	return nil, errors.New("fixed drive enumeration is only supported on Windows")
}
