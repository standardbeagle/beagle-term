//go:build !windows

package main

import "syscall"

// webDetachAttr: the web host gets its own session, so closing this terminal does not end it.
func webDetachAttr() *syscall.SysProcAttr { return &syscall.SysProcAttr{Setsid: true} }

// requestWebStop: SIGTERM, which the web host answers by stopping cleanly.
func requestWebStop(pid int) bool { return syscall.Kill(pid, syscall.SIGTERM) == nil }
