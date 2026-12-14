package metrics

import "math"

type GpuMetrics struct {
	Index              int      `json:"index"`
	Name               string   `json:"name"`
	Vendor             string   `json:"vendor,omitempty"`
	UtilizationPct     *float64 `json:"utilizationPct,omitempty"`
	MemoryUsedMB       *float64 `json:"memoryUsedMB,omitempty"`
	MemoryTotalMB      *float64 `json:"memoryTotalMB,omitempty"`
	TemperatureCelsius *float64 `json:"temperatureCelsius,omitempty"`
	PowerDrawWatts     *float64 `json:"powerDrawWatts,omitempty"`
}

type Metrics struct {
	CPUUsagePct           float64      `json:"cpuUsagePct"`
	MemoryUsagePct        float64      `json:"memoryUsagePct"`
	DiskFreePct           float64      `json:"diskFreePct"`
	GpuUsagePct           *float64     `json:"gpuUsagePct,omitempty"`
	GpuMemoryUsagePct     *float64     `json:"gpuMemoryUsagePct,omitempty"`
	GpuTemperatureCelsius *float64     `json:"gpuTemperatureCelsius,omitempty"`
	Gpus                  []GpuMetrics `json:"gpus,omitempty"`
}

type Collector interface {
	Collect() (*Metrics, error)
	IsRebootRequired() bool
	KernelVersion() string
	BootID() string
}

func NewCollector() Collector {
	return newDefaultCollector()
}

func round(val float64, precision int) float64 {
	ratio := math.Pow(10, float64(precision))
	return math.Round(val*ratio) / ratio
}
