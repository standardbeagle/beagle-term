package main

import (
	"fmt"
	"strings"
	"testing"
	"time"
)

// What the server ended by itself is where a person looks for what happened to a process: the latest first, and not all of it.
func TestPrintEnded_LatestFirstAndBounded(t *testing.T) {
	var out strings.Builder
	printEnded(&out, nil)
	if out.Len() != 0 {
		t.Fatalf("nothing ended, but it says %q", out.String())
	}
	var ended []reapedEntry
	for i := 1; i <= endedShown+5; i++ {
		ended = append(ended, reapedEntry{Pid: 100 + i, Command: fmt.Sprintf("job-%d.", i), Reason: "its agent (pid 7) has ended", At: time.Now()})
	}
	printEnded(&out, ended)
	text := out.String()
	if first, last := strings.Index(text, "job-15."), strings.Index(text, "job-6."); first < 0 || last < first {
		t.Errorf("not the latest first:\n%s", text)
	}
	if strings.Contains(text, "job-5.") || !strings.Contains(text, "its agent (pid 7) has ended") {
		t.Errorf("wrong rows:\n%s", text)
	}
}
