package metrics

import (
	"testing"
)

func TestParseNvidiaSmiMetricsCSV(t *testing.T) {
	raw := `0, NVIDIA GeForce RTX 3090, 42, 8192, 24576, 58, 185.20
1, NVIDIA T4, [N/A], 1024, 16384, 49, 25.50`

	gpus := parseNvidiaSmiMetricsCSV(raw)
	if len(gpus) != 2 {
		t.Fatalf("expected 2 GPUs, got %d", len(gpus))
	}

	if gpus[0].Name != "NVIDIA GeForce RTX 3090" || gpus[0].Vendor != "NVIDIA" {
		t.Errorf("unexpected GPU 0 metadata: %+v", gpus[0])
	}
	if gpus[0].UtilizationPct == nil || *gpus[0].UtilizationPct != 42 {
		t.Errorf("expected GPU 0 util 42, got %v", gpus[0].UtilizationPct)
	}
	if gpus[0].PowerDrawWatts == nil || *gpus[0].PowerDrawWatts != 185.2 {
		t.Errorf("expected GPU 0 power 185.2, got %v", gpus[0].PowerDrawWatts)
	}
	if gpus[1].UtilizationPct != nil {
		t.Errorf("expected GPU 1 util nil for [N/A], got %v", *gpus[1].UtilizationPct)
	}

	avgUtil, memPct, maxTemp := aggregateGpuMetrics(gpus)
	if avgUtil == nil || *avgUtil != 42 {
		t.Errorf("expected avgUtil 42, got %v", avgUtil)
	}
	if memPct == nil || *memPct != 22.5 {
		t.Errorf("expected memPct 22.5, got %v", memPct)
	}
	if maxTemp == nil || *maxTemp != 58 {
		t.Errorf("expected maxTemp 58, got %v", maxTemp)
	}
}
