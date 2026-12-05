//go:build windows

package main

import "syscall"

// webDetachAttr: its own process group, so this console's Ctrl+C does not reach the web host.
func webDetachAttr() *syscall.SysProcAttr {
	return &syscall.SysProcAttr{CreationFlags: syscall.CREATE_NEW_PROCESS_GROUP}
}
