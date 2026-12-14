//go:build linux

package hardware

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

func inspectLinuxGpus(ctx context.Context) []GpuDevice {
	gpus := inspectNvidiaSmiInventory(ctx)
	seenPci := make(map[string]bool)
	for _, g := range gpus {
		if g.PciBusID != "" {
			seenPci[strings.ToLower(g.PciBusID)] = true
		}
	}

	pciGpus := scanLinuxPciGpus(ctx, "/sys/bus/pci/devices", seenPci)
	gpus = append(gpus, pciGpus...)
	return gpus
}

func scanLinuxPciGpus(ctx context.Context, pciRoot string, seenPci map[string]bool) []GpuDevice {
	entries, err := os.ReadDir(pciRoot)
	if err != nil {
		return nil
	}

	var busIDs []string
	for _, entry := range entries {
		busIDs = append(busIDs, entry.Name())
	}
	sort.Strings(busIDs)

	var result []GpuDevice
	for _, busID := range busIDs {
		normBus := normalizePciBusID(busID)
		if seenPci[normBus] {
			continue
		}

		devDir := filepath.Join(pciRoot, busID)
		classCode := strings.ToLower(readTrimmedFile(filepath.Join(devDir, "class")))
		// 0x0300xx = VGA compatible controller, 0x0302xx = 3D controller
		if !strings.HasPrefix(classCode, "0x0300") && !strings.HasPrefix(classCode, "0x0302") {
			continue
		}

		vendorID := readTrimmedFile(filepath.Join(devDir, "vendor"))
		deviceID := readTrimmedFile(filepath.Join(devDir, "device"))
		vendor := vendorNameFromPCI(vendorID)

		var driver string
		if target, err := os.Readlink(filepath.Join(devDir, "driver")); err == nil {
			driver = filepath.Base(target)
		}
		isPassthrough := driver == "vfio-pci"

		name := resolveLspciDeviceName(ctx, busID)
		if name == "" {
			if vendor != "" {
				name = fmt.Sprintf("%s GPU (%s)", vendor, strings.TrimPrefix(deviceID, "0x"))
			} else {
				name = fmt.Sprintf("PCI Display Controller (%s:%s)", strings.TrimPrefix(vendorID, "0x"), strings.TrimPrefix(deviceID, "0x"))
			}
		}

		gpu := GpuDevice{
			DeviceID:      normBus,
			Name:          name,
			Vendor:        vendor,
			PciBusID:      normBus,
			Driver:        driver,
			Status:        "Ok",
			IsPassthrough: isPassthrough,
			Source:        "Agent",
			Attributes: map[string]string{
				"pciClass": classCode,
			},
		}

		if !isPassthrough {
			enrichFromDrmSysfs(filepath.Join(devDir, "drm"), &gpu)
		}

		result = append(result, gpu)
	}

	return result
}

func enrichFromDrmSysfs(drmDir string, gpu *GpuDevice) {
	entries, err := os.ReadDir(drmDir)
	if err != nil {
		return
	}
	for _, entry := range entries {
		name := entry.Name()
		if !strings.HasPrefix(name, "card") || strings.Contains(name, "-") {
			continue
		}
		devPath := filepath.Join(drmDir, name, "device")
		if busy := readTrimmedFile(filepath.Join(devPath, "gpu_busy_percent")); busy != "" {
			gpu.UtilizationPct = parseOptionalFloat(busy, 1)
		}
		if usedStr := readTrimmedFile(filepath.Join(devPath, "mem_info_vram_used")); usedStr != "" {
			if totalStr := readTrimmedFile(filepath.Join(devPath, "mem_info_vram_total")); totalStr != "" {
				used, err1 := strconv.ParseFloat(usedStr, 64)
				total, err2 := strconv.ParseFloat(totalStr, 64)
				if err1 == nil && err2 == nil && total > 0 {
					gpu.VramUsedMB = parseOptionalFloat(fmt.Sprintf("%f", used/(1024*1024)), 1)
					gpu.VramTotalMB = parseOptionalFloat(fmt.Sprintf("%f", total/(1024*1024)), 1)
				}
			}
		}

		hwmonEntries, err := os.ReadDir(filepath.Join(devPath, "hwmon"))
		if err == nil {
			for _, hw := range hwmonEntries {
				if !hw.IsDir() {
					continue
				}
				hwDir := filepath.Join(devPath, "hwmon", hw.Name())
				if gpu.TemperatureC == nil {
					if raw := readTrimmedFile(filepath.Join(hwDir, "temp1_input")); raw != "" {
						if milli, err := strconv.ParseFloat(raw, 64); err == nil && milli > 0 {
							gpu.TemperatureC = parseOptionalFloat(fmt.Sprintf("%f", milli/1000.0), 1)
						}
					}
				}
				if gpu.PowerDrawWatts == nil {
					if raw := readTrimmedFile(filepath.Join(hwDir, "power1_average")); raw != "" {
						if micro, err := strconv.ParseFloat(raw, 64); err == nil && micro >= 0 {
							gpu.PowerDrawWatts = parseOptionalFloat(fmt.Sprintf("%f", micro/1000000.0), 1)
						}
					}
				}
			}
		}
		break
	}
}

func resolveLspciDeviceName(ctx context.Context, busID string) string {
	if _, err := exec.LookPath("lspci"); err != nil {
		return ""
	}
	cmdCtx, cancel := context.WithTimeout(ctx, 2*time.Second)
	defer cancel()
	out, err := exec.CommandContext(cmdCtx, "lspci", "-s", busID).Output()
	if err != nil || len(out) == 0 {
		return ""
	}
	line := strings.TrimSpace(string(out))
	// Format: "01:00.0 VGA compatible controller: NVIDIA Corporation GA102 [GeForce RTX 3090] (rev a1)"
	if idx := strings.Index(line, ": "); idx >= 0 {
		rest := strings.TrimSpace(line[idx+2:])
		if revIdx := strings.LastIndex(rest, " (rev "); revIdx > 0 {
			rest = strings.TrimSpace(rest[:revIdx])
		}
		return rest
	}
	return ""
}

func readTrimmedFile(path string) string {
	data, err := os.ReadFile(path)
	if err != nil {
		return ""
	}
	return strings.TrimSpace(string(data))
}

func vendorNameFromPCI(vendorID string) string {
	switch strings.ToLower(strings.TrimSpace(vendorID)) {
	case "0x10de":
		return "NVIDIA"
	case "0x1002":
		return "AMD"
	case "0x8086":
		return "Intel"
	case "0x1a03":
		return "ASPEED"
	case "0x102b":
		return "Matrox"
	default:
		return ""
	}
}
