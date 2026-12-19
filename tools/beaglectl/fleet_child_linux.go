//go:build linux

package main

import (
	"os"
	"os/exec"
	"runtime"
	"syscall"
)

// endSignals are the signals passed on to a lease's child (and so not fatal to this process).
var endSignals = []os.Signal{syscall.SIGTERM, syscall.SIGHUP}

// childEndsWithParent has the kernel send the child SIGTERM when this process dies, however it dies.
// Pdeathsig fires when the THREAD that forked exits, and Go may retire that thread while the child
// lives, so the starting goroutine keeps its thread until the child is waited for (the returned unlock).
func childEndsWithParent(cmd *exec.Cmd) func() {
	runtime.LockOSThread()
	cmd.SysProcAttr = &syscall.SysProcAttr{Pdeathsig: syscall.SIGTERM}
	return runtime.UnlockOSThread
}

func signalExitCode(sig os.Signal) int {
	if s, ok := sig.(syscall.Signal); ok {
		return 128 + int(s)
	}
	return 1
}
