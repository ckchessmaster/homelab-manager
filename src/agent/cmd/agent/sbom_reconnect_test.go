package main

import (
	"errors"
	"sync"
	"testing"
)

func TestActiveSessionWriter_RoutesToNewSessionAfterReconnect(t *testing.T) {
	w := newActiveSessionWriter()

	var mu sync.Mutex
	var s1, s2 []string
	w.Set("s1", func(v interface{}) error {
		mu.Lock()
		defer mu.Unlock()
		s1 = append(s1, v.(string))
		return nil
	})

	if err := w.WriteJSON("before", false); err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	// Simulate reconnect: s2 binds before s1's deferred Clear runs.
	w.Set("s2", func(v interface{}) error {
		mu.Lock()
		defer mu.Unlock()
		s2 = append(s2, v.(string))
		return nil
	})
	w.Clear("s1") // must NOT clear s2

	if err := w.WriteJSON("after", false); err != nil {
		t.Fatalf("unexpected error after reconnect: %v", err)
	}

	if len(s1) != 1 || s1[0] != "before" {
		t.Fatalf("unexpected s1 frames: %v", s1)
	}
	if len(s2) != 1 || s2[0] != "after" {
		t.Fatalf("unexpected s2 frames: %v", s2)
	}
}

func TestActiveSessionWriter_BuffersTerminalFrameAcrossDisconnect(t *testing.T) {
	w := newActiveSessionWriter()

	// No session connected: non-terminal frame drops, terminal frame buffers.
	if err := w.WriteJSON("progress-1", false); err == nil {
		t.Fatal("expected error while disconnected")
	}
	if err := w.WriteJSON("terminal-ok", true); err == nil {
		t.Fatal("expected error while disconnected")
	}

	// Session with failing write also re-buffers terminal frame.
	w.Set("s1", func(v interface{}) error {
		return errors.New("broken pipe")
	})
	if err := w.WriteJSON("terminal-2", true); err == nil {
		t.Fatal("expected error on broken pipe")
	}

	var delivered []string
	w.Set("s2", func(v interface{}) error {
		delivered = append(delivered, v.(string))
		return nil
	})

	if len(delivered) != 2 || delivered[0] != "terminal-ok" || delivered[1] != "terminal-2" {
		t.Fatalf("expected both terminal frames flushed in order, got %v", delivered)
	}
}

func TestActiveSessionWriter_ClearDropsOnlyMatchingSession(t *testing.T) {
	w := newActiveSessionWriter()

	w.Set("s1", func(v interface{}) error { return nil })
	w.Clear("s1")

	if err := w.WriteJSON("dropped", false); err == nil {
		t.Fatal("expected error after active session cleared")
	}
}
