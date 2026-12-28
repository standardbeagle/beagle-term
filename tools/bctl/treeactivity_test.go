package main

import (
	"fmt"
	"os"
	"path/filepath"
	"testing"
)

// fakeProc writes one process into a /proc-shaped directory.
func fakeProc(t *testing.T, root string, pid, ppid int, ticks, chars uint64) {
	t.Helper()
	dir := filepath.Join(root, fmt.Sprint(pid))
	if err := os.MkdirAll(dir, 0o755); err != nil {
		t.Fatal(err)
	}
	stat := fmt.Sprintf("%d (cmd) S %d 1 1 0 -1 0 0 0 0 0 %d 0 0 0 20 0 1 0 1 1 1 0\n", pid, ppid, ticks)
	if err := os.WriteFile(filepath.Join(dir, "stat"), []byte(stat), 0o644); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(dir, "io"), []byte(fmt.Sprintf("rchar: %d\nwchar: 0\n", chars)), 0o644); err != nil {
		t.Fatal(err)
	}
}

func TestTreeActivity_SeesCpuBytesAndProcesses_AndNotItself(t *testing.T) {
	root := t.TempDir()
	a := &treeActivity{root: root, pid: 10}
	if _, known := a.worked(); known {
		t.Fatal("known without a /proc")
	}
	look := func(what string, want bool) {
		t.Helper()
		if got, known := a.worked(); !known || got != want {
			t.Fatalf("%s: active=%v known=%v, want %v", what, got, known, want)
		}
	}
	fakeProc(t, root, 10, 1, 100, 100)
	fakeProc(t, root, 11, 10, 50, 5000)
	fakeProc(t, root, 12, 11, 0, 0)
	look("the first look", true)
	fakeProc(t, root, 10, 1, 900, 90000) // the renewing command itself
	fakeProc(t, root, 11, 10, 52, 5100)
	look("a process that only wakes now and then", false)
	fakeProc(t, root, 12, 11, 8, 0)
	look("cpu in a grandchild", true)
	fakeProc(t, root, 12, 11, 8, 4096)
	look("bytes", true)
	fakeProc(t, root, 13, 12, 0, 0)
	look("a new process", true)
	look("nothing", false)
}
