package main

import (
	"context"
	"sync"
	"testing"
	"time"
)

func TestSBOMCancelRegistry_ExactJobIDCancelsOnlyThatJob(t *testing.T) {
	registry := newSBOMCancelRegistry()

	ctxA, cancelA := context.WithCancel(context.Background())
	ctxB, cancelB := context.WithCancel(context.Background())
	defer cancelA()
	defer cancelB()

	registry.register("job-a", cancelA)
	registry.register("job-b", cancelB)

	if got := registry.cancel("job-a", "collect_sbom"); got != 1 {
		t.Errorf("expected 1 canceled, got %d", got)
	}
	if ctxA.Err() == nil {
		t.Error("expected job-a context canceled")
	}
	if ctxB.Err() != nil {
		t.Error("expected job-b context NOT canceled")
	}

	// Unknown job id cancels nothing.
	if got := registry.cancel("job-unknown", "collect_sbom"); got != 0 {
		t.Errorf("expected 0 canceled for unknown job, got %d", got)
	}
}

func TestSBOMCancelRegistry_WildcardJobIDCancelsAllSBOMRuns(t *testing.T) {
	registry := newSBOMCancelRegistry()

	ctx1, cancel1 := context.WithCancel(context.Background())
	ctx2, cancel2 := context.WithCancel(context.Background())
	defer cancel1()
	defer cancel2()

	registry.register("job-1", cancel1)
	registry.register("job-2", cancel2)

	// Empty job id + collect_sbom command: fleet-wide wildcard cancel.
	if got := registry.cancel("", "collect_sbom"); got != 2 {
		t.Errorf("expected 2 canceled, got %d", got)
	}
	if ctx1.Err() == nil || ctx2.Err() == nil {
		t.Error("expected both SBOM runs canceled")
	}

	// Zero GUID (Guid.Empty from the API's cross-replica cancel envelope) also
	// acts as the wildcard — the receiving pod may not know the originating
	// pod's random jobId.
	registry.unregister("job-1")
	registry.unregister("job-2")
	registry.register("job-3", cancel1)
	if got := registry.cancel("00000000-0000-0000-0000-000000000000", "collect_sbom"); got != 1 {
		t.Errorf("expected 1 canceled for zero-GUID wildcard, got %d", got)
	}
	if ctx1.Err() == nil {
		t.Error("expected job-3 canceled via zero-GUID wildcard")
	}
}

func TestSBOMCancelRegistry_WildcardIgnoresNonSBOMCommands(t *testing.T) {
	registry := newSBOMCancelRegistry()

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	registry.register("job-1", cancel)

	if got := registry.cancel("", "reboot_host"); got != 0 {
		t.Errorf("expected 0 canceled for non-SBOM wildcard command, got %d", got)
	}
	if ctx.Err() != nil {
		t.Error("expected SBOM run NOT canceled for non-SBOM command")
	}
}

func TestSBOMCancelRegistry_UnregisterStopsCancellation(t *testing.T) {
	registry := newSBOMCancelRegistry()

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	registry.register("job-1", cancel)
	registry.unregister("job-1")

	if got := registry.cancel("job-1", "collect_sbom"); got != 0 {
		t.Errorf("expected 0 canceled after unregister, got %d", got)
	}
	if ctx.Err() != nil {
		t.Error("expected unregistered run NOT canceled")
	}
}

// TestSBOMCancelRegistry_ConcurrentUse exercises register/unregister/cancel
// under the race detector (the WebSocket reader loop registers while CANCEL_COMMAND
// messages cancel concurrently).
func TestSBOMCancelRegistry_ConcurrentUse(t *testing.T) {
	registry := newSBOMCancelRegistry()

	var wg sync.WaitGroup
	for i := 0; i < 16; i++ {
		wg.Add(3)
		go func(i int) {
			defer wg.Done()
			_, cancel := context.WithCancel(context.Background())
			jobID := "job-" + string(rune('a'+i))
			registry.register(jobID, cancel)
			time.Sleep(time.Millisecond)
			registry.cancel(jobID, "collect_sbom")
			registry.unregister(jobID)
			cancel()
		}(i)
		go func() {
			defer wg.Done()
			registry.cancel("", "collect_sbom")
		}()
		go func() {
			defer wg.Done()
			registry.cancel("job-missing", "collect_sbom")
		}()
	}
	wg.Wait()
}