package main

import (
	"os"
	"os/signal"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
)

func TestAChildEndedByCtrlC_IsReportedAsAShellDoes(t *testing.T) {
	if signal.Ignored(os.Interrupt) {
		t.Skip("this test run was started with SIGINT ignored")
	}
	code, err := runChild([]string{"sh", "-c", "kill -INT $$"}, nil)
	if err != nil || code != 130 {
		t.Fatalf("secret run: code %d err %v", code, err)
	}
}

// The child's own record of what it ignores, bit 2 being SIGINT: with it set, Ctrl+C does nothing in the child.
func TestAChildCanBeStoppedWithCtrlC(t *testing.T) {
	if signal.Ignored(os.Interrupt) {
		t.Skip("this test run was started with SIGINT ignored")
	}
	assertChildHearsCtrlC(t, func(argv []string) error { _, err := runChild(argv, nil); return err })
}

func assertChildHearsCtrlC(t *testing.T, run func(argv []string) error) {
	t.Helper()
	status := filepath.Join(t.TempDir(), "status")
	if err := run([]string{"cp", "/proc/self/status", status}); err != nil {
		t.Fatal(err)
	}
	raw, err := os.ReadFile(status)
	if err != nil {
		t.Fatal(err)
	}
	_, rest, ok := strings.Cut(string(raw), "SigIgn:")
	if !ok {
		t.Fatalf("no SigIgn in %q", raw)
	}
	mask, err := strconv.ParseUint(strings.Fields(rest)[0], 16, 64)
	if err != nil {
		t.Fatal(err)
	}
	if mask&2 != 0 {
		t.Fatalf("the child ignores SIGINT (SigIgn %x)", mask)
	}
}
