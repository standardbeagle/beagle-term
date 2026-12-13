//go:build !linux

package main

import (
	"os"
	"os/exec"
	"syscall"
)

// endSignals: see fleet_child_linux.go. Elsewhere there is no parent-death signal, so a SIGKILLed
// beaglectl still leaves its child running; the lease expires on its TTL.
var endSignals = []os.Signal{syscall.SIGTERM}

func childEndsWithParent(*exec.Cmd) func() { return func() {} }

func signalExitCode(sig os.Signal) int {
	if s, ok := sig.(syscall.Signal); ok {
		return 128 + int(s)
	}
	return 1
}
