//go:build windows

package hardware

import (
	"context"
	"encoding/json"
	"math"
	"os/exec"
	"strings"
	"time"
)

type winVideoController struct {
	Name                 string      `json:"Name"`
	AdapterCompatibility string      `json:"AdapterCompatibility"`
	DriverVersion        string      `json:"DriverVersion"`
	AdapterRAM           interface{} `json:"AdapterRAM"`
	PNPDeviceID          string      `json:"PNPDeviceID"`
	Status               string      `json:"Status"`
}

func inspectWindowsGpus(ctx context.Context) []GpuDevice {
	nvGpus := inspectNvidiaSmiInventory(ctx)
	cimGpus := inspectWin32VideoControllers(ctx)

	if len(nvGpus) == 0 {
		return cimGpus
	}

	// Merge Win32_VideoController entries that aren't already covered by nvidia-smi
	result := make([]GpuDevice, len(nvGpus))
	copy(result, nvGpus)

	for _, cg := range cimGpus {
		matched := false
		for _, nv := range result {
			if strings.EqualFold(nv.Vendor, "NVIDIA") &&
				(strings.Contains(strings.ToLower(cg.Name), "nvidia") || strings.Contains(strings.ToLower(cg.Vendor), "nvidia")) {
				matched = true
				break
			}
		}
		if !matched {
			result = append(result, cg)
		}
	}

	return result
}

func inspectWin32VideoControllers(ctx context.Context) []GpuDevice {
	cmdCtx, cancel := context.WithTimeout(ctx, 8*time.Second)
	defer cancel()

	psScript := `Get-CimInstance Win32_VideoController | Select-Object Name, AdapterCompatibility, DriverVersion, AdapterRAM, PNPDeviceID, Status | ConvertTo-Json -Compress`
	cmd := exec.CommandContext(cmdCtx, "powershell", "-NoProfile", "-NonInteractive", "-Command", psScript)
	out, err := cmd.Output()
	if err != nil || len(out) == 0 {
		return nil
	}

	var controllers []winVideoController
	trimmed := strings.TrimSpace(string(out))
	if strings.HasPrefix(trimmed, "[") {
		_ = json.Unmarshal([]byte(trimmed), &controllers)
	} else if strings.HasPrefix(trimmed, "{") {
		var single winVideoController
		if err := json.Unmarshal([]byte(trimmed), &single); err == nil {
			controllers = append(controllers, single)
		}
	}

	var gpus []GpuDevice
	for _, c := range controllers {
		name := strings.TrimSpace(c.Name)
		if name == "" {
			continue
		}
		vendor := strings.TrimSpace(c.AdapterCompatibility)
		if strings.Contains(strings.ToLower(vendor), "nvidia") || strings.Contains(strings.ToLower(name), "nvidia") {
			vendor = "NVIDIA"
		} else if strings.Contains(strings.ToLower(vendor), "advanced micro") || strings.Contains(strings.ToLower(vendor), "amd") || strings.Contains(strings.ToLower(name), "radeon") {
			vendor = "AMD"
		} else if strings.Contains(strings.ToLower(vendor), "intel") || strings.Contains(strings.ToLower(name), "intel") {
			vendor = "Intel"
		}

		var vramMB *float64
		if bytes := parseWinInt64(c.AdapterRAM); bytes > 0 {
			mb := math.Round(float64(bytes)/(1024*1024)*10) / 10
			vramMB = &mb
		}

		status := "Ok"
		if strings.EqualFold(c.Status, "Error") || strings.EqualFold(c.Status, "Degraded") {
			status = "Critical"
		} else if !strings.EqualFold(c.Status, "OK") && c.Status != "" {
			status = "Warning"
		}

		devID := strings.TrimSpace(c.PNPDeviceID)
		if devID == "" {
			devID = name
		}

		gpus = append(gpus, GpuDevice{
			DeviceID:      devID,
			Name:          name,
			Vendor:        vendor,
			DriverVersion: strings.TrimSpace(c.DriverVersion),
			VramTotalMB:   vramMB,
			Status:        status,
			Source:        "Agent",
			Attributes:    make(map[string]string),
		})
	}

	return gpus
}
