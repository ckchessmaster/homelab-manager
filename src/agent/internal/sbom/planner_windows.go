//go:build windows

package sbom

import (
	"fmt"
	"unsafe"

	"golang.org/x/sys/windows"
)

// driveTypeFixed is the GetDriveTypeW return value for local fixed disks
// (hard drives, SSDs, and their partitions). Removable media, network
// shares, optical drives, and RAM drives are never planned as chunks.
const driveTypeFixed = 3

var modkernel32Drives = windows.NewLazySystemDLL("kernel32.dll")
var procGetDriveTypeW = modkernel32Drives.NewProc("GetDriveTypeW")

// defaultListFixedDrives enumerates the local fixed drives on the host
// (GetDriveTypeW == DRIVE_FIXED for 'A:\' through 'Z:\'), returned as drive
// roots like 'C:\'. When enumeration yields nothing (or fails outright), the
// caller falls back to %SystemDrive% — a missing drive list must never drop
// SBOM coverage.
func defaultListFixedDrives() ([]string, error) {
	var drives []string
	for letter := byte('A'); letter <= 'Z'; letter++ {
		root := string([]byte{letter}) + `:\`
		pathPtr, err := windows.UTF16PtrFromString(root)
		if err != nil {
			continue
		}
		r1, _, _ := procGetDriveTypeW.Call(uintptr(unsafe.Pointer(pathPtr)))
		if uint32(r1) == driveTypeFixed {
			drives = append(drives, root)
		}
	}
	if len(drives) == 0 {
		return nil, fmt.Errorf("GetDriveTypeW found no fixed drives")
	}
	return drives, nil
}
