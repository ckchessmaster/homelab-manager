//go:build linux

package metrics

import (
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
)

func collectLinuxGpuMetrics() []GpuMetrics {
	gpus := collectNvidiaSmiMetrics()
	hasNvidia := len(gpus) > 0

	drmGpus := collectLinuxDrmMetrics("/sys/class/drm", hasNvidia, len(gpus))
	gpus = append(gpus, drmGpus...)

	if len(gpus) == 0 {
		return nil
	}
	return gpus
}

func collectLinuxDrmMetrics(drmRoot string, skipNvidia bool, startIndex int) []GpuMetrics {
	entries, err := os.ReadDir(drmRoot)
	if err != nil {
		return nil
	}

	var cardNames []string
	for _, entry := range entries {
		name := entry.Name()
		if strings.HasPrefix(name, "card") && !strings.Contains(name, "-") {
			cardNames = append(cardNames, name)
		}
	}
	sort.Strings(cardNames)

	var result []GpuMetrics
	for _, card := range cardNames {
		deviceDir := filepath.Join(drmRoot, card, "device")
		vendorID := readTrimmedFile(filepath.Join(deviceDir, "vendor"))
		if skipNvidia && strings.EqualFold(vendorID, "0x10de") {
			continue
		}

		vendor := vendorNameFromPCI(vendorID)
		if vendor == "" {
			continue
		}

		var utilPct *float64
		if busyStr := readTrimmedFile(filepath.Join(deviceDir, "gpu_busy_percent")); busyStr != "" {
			if val, err := strconv.ParseFloat(busyStr, 64); err == nil {
				v := round(val, 1)
				utilPct = &v
			}
		}

		var memUsedMB, memTotalMB *float64
		if usedStr := readTrimmedFile(filepath.Join(deviceDir, "mem_info_vram_used")); usedStr != "" {
			if totalStr := readTrimmedFile(filepath.Join(deviceDir, "mem_info_vram_total")); totalStr != "" {
				used, err1 := strconv.ParseFloat(usedStr, 64)
				total, err2 := strconv.ParseFloat(totalStr, 64)
				if err1 == nil && err2 == nil && total > 0 {
					u := round(used/(1024*1024), 1)
					t := round(total/(1024*1024), 1)
					memUsedMB = &u
					memTotalMB = &t
				}
			}
		}

		tempC, powerW := readDrmHwmonMetrics(filepath.Join(deviceDir, "hwmon"))

		if utilPct == nil && memTotalMB == nil && tempC == nil && powerW == nil {
			continue
		}

		name := vendor + " GPU"
		if label := readTrimmedFile(filepath.Join(deviceDir, "product_name")); label != "" {
			name = label
		}

		result = append(result, GpuMetrics{
			Index:              startIndex + len(result),
			Name:               name,
			Vendor:             vendor,
			UtilizationPct:     utilPct,
			MemoryUsedMB:       memUsedMB,
			MemoryTotalMB:      memTotalMB,
			TemperatureCelsius: tempC,
			PowerDrawWatts:     powerW,
		})
	}

	return result
}

func readDrmHwmonMetrics(hwmonRoot string) (tempC *float64, powerW *float64) {
	entries, err := os.ReadDir(hwmonRoot)
	if err != nil {
		return nil, nil
	}

	for _, entry := range entries {
		if !entry.IsDir() {
			continue
		}
		dir := filepath.Join(hwmonRoot, entry.Name())
		if tempC == nil {
			if raw := readTrimmedFile(filepath.Join(dir, "temp1_input")); raw != "" {
				if milli, err := strconv.ParseFloat(raw, 64); err == nil && milli > 0 {
					v := round(milli/1000.0, 1)
					tempC = &v
				}
			}
		}
		if powerW == nil {
			if raw := readTrimmedFile(filepath.Join(dir, "power1_average")); raw != "" {
				if micro, err := strconv.ParseFloat(raw, 64); err == nil && micro >= 0 {
					v := round(micro/1000000.0, 1)
					powerW = &v
				}
			}
		}
	}

	return tempC, powerW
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
	default:
		return ""
	}
}
