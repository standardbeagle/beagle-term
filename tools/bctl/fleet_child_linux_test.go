//go:build linux

package main

import (
	"bufio"
	"fmt"
	"os"
	"os/exec"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"testing"
	"time"
)

// The helper process: runFleetChild over a shell that prints its pid and sleeps, then exits with
// runFleetChild's code. The tests below signal the helper the way a stopped agent task would.
func TestFleetChildHelper(t *testing.T) {
	if os.Getenv("BCTL_FLEET_CHILD_HELPER") != "1" {
		t.Skip("helper process only")
	}
	os.Exit(runFleetChild([]string{"sh", "-c", "echo $$; exec sleep 60"}, nil))
}

func startFleetChildHelper(t *testing.T) (*exec.Cmd, int) {
	t.Helper()
	h := exec.Command(os.Args[0], "-test.run=^TestFleetChildHelper$")
	h.Env = append(os.Environ(), "BCTL_FLEET_CHILD_HELPER=1")
	out, err := h.StdoutPipe()
	if err != nil {
		t.Fatal(err)
	}
	if err := h.Start(); err != nil {
		t.Fatal(err)
	}
	line := make(chan string, 1)
	go func() {
		s := bufio.NewScanner(out)
		if s.Scan() {
			line <- s.Text()
		}
	}()
	select {
	case l := <-line:
		pid, err := strconv.Atoi(strings.TrimSpace(l))
		if err != nil {
			t.Fatalf("child pid: %q", l)
		}
		return h, pid
	case <-time.After(10 * time.Second):
		_ = h.Process.Kill()
		t.Fatal("the child never started")
	}
	return nil, 0
}

func waitGone(pid int, within time.Duration) bool {
	for end := time.Now().Add(within); time.Now().Before(end); time.Sleep(20 * time.Millisecond) {
		// A zombie still answers kill(0); read its state instead.
		b, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid))
		if err != nil {
			return true
		}
		if f := strings.Fields(string(b[strings.LastIndexByte(string(b), ')')+1:])); len(f) > 0 && f[0] == "Z" {
			return true
		}
	}
	return false
}

// A TERM aimed at `bctl fleet lease -- cmd` used to kill it on the spot: no release, and the
// child ran on with no lease. Now the child is ended first and bctl returns (to release).
func TestALeaseChild_IsEndedByATermToBctl_WhichThenReturns(t *testing.T) {
	h, child := startFleetChildHelper(t)
	if err := h.Process.Signal(syscall.SIGTERM); err != nil {
		t.Fatal(err)
	}
	done := make(chan error, 1)
	go func() { done <- h.Wait() }()
	select {
	case err := <-done:
		ee, ok := err.(*exec.ExitError)
		if !ok || ee.ExitCode() != 128+int(syscall.SIGTERM) {
			t.Fatalf("bctl should return 143 after its child ended, got %v", err)
		}
	case <-time.After(10 * time.Second):
		_ = h.Process.Kill()
		t.Fatal("bctl did not return after TERM")
	}
	if !waitGone(child, 5*time.Second) {
		t.Fatalf("child %d outlived its lease", child)
	}
}

// A SIGKILL cannot be caught: the kernel ends the child instead (Pdeathsig), so nothing runs unleased.
func TestALeaseChild_EndsWhenBctlIsKilled(t *testing.T) {
	h, child := startFleetChildHelper(t)
	_ = h.Process.Kill()
	_, _ = h.Process.Wait()
	if !waitGone(child, 5*time.Second) {
		_ = syscall.Kill(child, syscall.SIGKILL)
		t.Fatalf("child %d outlived a killed bctl", child)
	}
}

func TestALeasedChildHearsCtrlC_AndItsEndIsReportedAsAShellDoes(t *testing.T) {
	if signal.Ignored(os.Interrupt) {
		t.Skip("this test run was started with SIGINT ignored")
	}
	assertChildHearsCtrlC(t, func(argv []string) error { runFleetChild(argv, nil); return nil })
	if code := runFleetChild([]string{"sh", "-c", "kill -INT $$"}, nil); code != 130 {
		t.Fatalf("code %d", code)
	}
}
