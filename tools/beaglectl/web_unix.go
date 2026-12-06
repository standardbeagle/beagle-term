//go:build !windows

package main

import "syscall"

// webDetachAttr: the web host gets its own session, so closing this terminal does not end it.
func webDetachAttr() *syscall.SysProcAttr { return &syscall.SysProcAttr{Setsid: true} }
