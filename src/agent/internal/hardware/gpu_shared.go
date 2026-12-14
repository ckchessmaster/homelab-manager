package hardware

import (
	"context"
	"fmt"
	"math"
	"os"
	"os/exec"
	"runtime"
	"strconv"
	"strings"
	"time"
)

func findNvidiaSmiPath() (string, bool) {
	if path, err := exec.LookPath("nvidia-smi"); err == nil {
		return path, true
	}

	if runtime.GOOS == "windows" {
		candidates := []string{
			`C:\Windows\System32\nvidia-smi.exe`,
			`C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe`,
		}
		for _, candidate := range candidates {
			if info, err := os.Stat(candidate); err == nil && !info.IsDir() {
				return candidate, true
			}
		}
	}

	return "", false
}

func inspectNvidiaSmiInventory(ctx context.Context) []GpuDevice {
	smiPath, ok := findNvidiaSmiPath()
	if !ok {
		return nil
	}

	cmdCtx, cancel := context.WithTimeout(ctx, 4*time.Second)
	defer cancel()

	cmd := exec.CommandContext(
		cmdCtx,
		smiPath,
		"--query-gpu=index,name,uuid,pci.bus_id,driver_version,memory.total,memory.used,utilization.gpu,temperature.gpu,power.draw,power.limit,fan.speed",
		"--format=csv,noheader,nounits",
	)
	out, err := cmd.Output()
	if err != nil || len(out) == 0 {
		return nil
	}

	return parseNvidiaSmiInventoryCSV(string(out))
}

func parseNvidiaSmiInventoryCSV(raw string) []GpuDevice {
	lines := strings.Split(strings.TrimSpace(raw), "\n")
	var gpus []GpuDevice

	for _, line := range lines {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		parts := strings.Split(line, ",")
		if len(parts) < 12 {
			continue
		}

		idx := strings.TrimSpace(parts[0])
		name := strings.TrimSpace(parts[1])
		if name == "" {
			continue
		}
		uuid := strings.TrimSpace(parts[2])
		pciBus := normalizePciBusID(parts[3])
		driverVer := strings.TrimSpace(parts[4])

		deviceID := fmt.Sprintf("gpu-%s", idx)
		if pciBus != "" {
			deviceID = pciBus
		}

		gpus = append(gpus, GpuDevice{
			DeviceID:        deviceID,
			Name:            name,
			Vendor:          "NVIDIA",
			PciBusID:        pciBus,
			Driver:          "nvidia",
			DriverVersion:   driverVer,
			SerialNumber:    uuid,
			VramTotalMB:     parseOptionalFloat(parts[5], 1),
			VramUsedMB:      parseOptionalFloat(parts[6], 1),
			UtilizationPct:  parseOptionalFloat(parts[7], 1),
			TemperatureC:    parseOptionalFloat(parts[8], 1),
			PowerDrawWatts:  parseOptionalFloat(parts[9], 1),
			PowerLimitWatts: parseOptionalFloat(parts[10], 1),
			FanSpeedPct:     parseOptionalFloat(parts[11], 1),
			Status:          "Ok",
			Source:          "Agent",
			Attributes:      make(map[string]string),
		})
	}

	return gpus
}

func normalizePciBusID(raw string) string {
	s := strings.ToLower(strings.TrimSpace(raw))
	// nvidia-smi emits 00000000:01:00.0 (8-digit domain); normalize to 0000:01:00.0
	if len(s) > 8 && s[8] == ':' && strings.HasPrefix(s, "0000") {
		return s[4:]
	}
	return s
}

func parseOptionalFloat(raw string, precision int) *float64 {
	s := strings.TrimSpace(raw)
	if s == "" || strings.EqualFold(s, "N/A") || strings.HasPrefix(s, "[") {
		return nil
	}
	v, err := strconv.ParseFloat(s, 64)
	if err != nil {
		return nil
	}
	ratio := math.Pow(10, float64(precision))
	rounded := math.Round(v*ratio) / ratio
	return &rounded
}
