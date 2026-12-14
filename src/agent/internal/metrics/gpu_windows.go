//go:build windows

package metrics

func collectWindowsGpuMetrics() []GpuMetrics {
	gpus := collectNvidiaSmiMetrics()
	if len(gpus) == 0 {
		return nil
	}
	return gpus
}
