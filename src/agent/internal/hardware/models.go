package hardware

type PhysicalDisk struct {
	DeviceID          string            `json:"deviceId"`
	Name              string            `json:"name,omitempty"`
	Model             string            `json:"model,omitempty"`
	SerialNumber      string            `json:"serialNumber,omitempty"`
	MediaType         string            `json:"mediaType"`
	SizeBytes         int64             `json:"sizeBytes"`
	Status            string            `json:"status"` // "Ok", "Warning", "Critical", "Unknown"
	WearOutPercentage *float64          `json:"wearOutPercentage,omitempty"`
	TemperatureC      *float64          `json:"temperatureCelsius,omitempty"`
	SmartHealthStatus string            `json:"smartHealthStatus,omitempty"`
	Attributes        map[string]string `json:"attributes,omitempty"`
}

type GpuDevice struct {
	DeviceID        string            `json:"deviceId"`
	Name            string            `json:"name"`
	Vendor          string            `json:"vendor,omitempty"`
	PciBusID        string            `json:"pciBusId,omitempty"`
	Driver          string            `json:"driver,omitempty"`
	DriverVersion   string            `json:"driverVersion,omitempty"`
	SerialNumber    string            `json:"serialNumber,omitempty"`
	VramTotalMB     *float64          `json:"vramTotalMB,omitempty"`
	VramUsedMB      *float64          `json:"vramUsedMB,omitempty"`
	UtilizationPct  *float64          `json:"utilizationPct,omitempty"`
	TemperatureC    *float64          `json:"temperatureCelsius,omitempty"`
	PowerDrawWatts  *float64          `json:"powerDrawWatts,omitempty"`
	PowerLimitWatts *float64          `json:"powerLimitWatts,omitempty"`
	FanSpeedPct     *float64          `json:"fanSpeedPct,omitempty"`
	Status          string            `json:"status"` // "Ok", "Warning", "Critical", "Unknown"
	IsPassthrough   bool              `json:"isPassthrough,omitempty"`
	Source          string            `json:"source,omitempty"`
	Attributes      map[string]string `json:"attributes,omitempty"`
}

type HardwareSummary struct {
	Disks        []PhysicalDisk `json:"disks"`
	Gpus         []GpuDevice    `json:"gpus,omitempty"`
	CollectedAt  string         `json:"collectedAt"`
	ScanDuration string         `json:"scanDuration,omitempty"`
}
