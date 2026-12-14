package hardware

import (
	"testing"
)

func TestParseNvidiaSmiInventoryCSV(t *testing.T) {
	raw := `0, NVIDIA GeForce RTX 3090, GPU-12345678-aaaa-bbbb-cccc-1234567890ab, 00000000:01:00.0, 550.54.14, 24576, 4096, 25, 52, 110.5, 350.0, 45`

	gpus := parseNvidiaSmiInventoryCSV(raw)
	if len(gpus) != 1 {
		t.Fatalf("expected 1 GPU, got %d", len(gpus))
	}

	g := gpus[0]
	if g.PciBusID != "0000:01:00.0" {
		t.Errorf("expected normalized PCI bus ID 0000:01:00.0, got %q", g.PciBusID)
	}
	if g.DriverVersion != "550.54.14" {
		t.Errorf("expected driver version 550.54.14, got %q", g.DriverVersion)
	}
	if g.VramTotalMB == nil || *g.VramTotalMB != 24576 {
		t.Errorf("expected VRAM total 24576, got %v", g.VramTotalMB)
	}
	if g.FanSpeedPct == nil || *g.FanSpeedPct != 45 {
		t.Errorf("expected fan speed 45, got %v", g.FanSpeedPct)
	}
}
