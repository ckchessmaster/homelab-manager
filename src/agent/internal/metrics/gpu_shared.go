package metrics

import (
	"context"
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

func collectNvidiaSmiMetrics() []GpuMetrics {
	smiPath, ok := findNvidiaSmiPath()
	if !ok {
		return nil
	}

	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()

	cmd := exec.CommandContext(
		ctx,
		smiPath,
		"--query-gpu=index,name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw",
		"--format=csv,noheader,nounits",
	)
	out, err := cmd.Output()
	if err != nil || len(out) == 0 {
		return nil
	}

	return parseNvidiaSmiMetricsCSV(string(out))
}

func parseNvidiaSmiMetricsCSV(raw string) []GpuMetrics {
	lines := strings.Split(strings.TrimSpace(raw), "\n")
	var gpus []GpuMetrics

	for _, line := range lines {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		parts := strings.Split(line, ",")
		if len(parts) < 7 {
			continue
		}

		idx, err := strconv.Atoi(strings.TrimSpace(parts[0]))
		if err != nil {
			idx = len(gpus)
		}
		name := strings.TrimSpace(parts[1])
		if name == "" {
			continue
		}

		gpu := GpuMetrics{
			Index:              idx,
			Name:               name,
			Vendor:             "NVIDIA",
			UtilizationPct:     parseOptionalFloat(parts[2], 1),
			MemoryUsedMB:       parseOptionalFloat(parts[3], 1),
			MemoryTotalMB:      parseOptionalFloat(parts[4], 1),
			TemperatureCelsius: parseOptionalFloat(parts[5], 1),
			PowerDrawWatts:     parseOptionalFloat(parts[6], 1),
		}
		gpus = append(gpus, gpu)
	}

	return gpus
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
	rounded := round(v, precision)
	return &rounded
}

func aggregateGpuMetrics(gpus []GpuMetrics) (*float64, *float64, *float64) {
	if len(gpus) == 0 {
		return nil, nil, nil
	}

	var utilSum float64
	var utilCount int
	var memUsedSum float64
	var memTotalSum float64
	var maxTemp *float64

	for _, g := range gpus {
		if g.UtilizationPct != nil {
			utilSum += *g.UtilizationPct
			utilCount++
		}
		if g.MemoryUsedMB != nil && g.MemoryTotalMB != nil && *g.MemoryTotalMB > 0 {
			memUsedSum += *g.MemoryUsedMB
			memTotalSum += *g.MemoryTotalMB
		}
		if g.TemperatureCelsius != nil {
			if maxTemp == nil || *g.TemperatureCelsius > *maxTemp {
				t := *g.TemperatureCelsius
				maxTemp = &t
			}
		}
	}

	var avgUtil *float64
	if utilCount > 0 {
		v := round(utilSum/float64(utilCount), 1)
		avgUtil = &v
	}

	var memPct *float64
	if memTotalSum > 0 {
		v := round((memUsedSum/memTotalSum)*100.0, 1)
		memPct = &v
	}

	return avgUtil, memPct, maxTemp
}
