//go:build windows

package main

import "syscall"

// webDetachAttr: its own process group, so this console's Ctrl+C does not reach the web host, and no
// console window (beagle-web is a console app; CREATE_NO_WINDOW keeps it from opening one).
func webDetachAttr() *syscall.SysProcAttr {
	const createNoWindow = 0x08000000
	return &syscall.SysProcAttr{CreationFlags: syscall.CREATE_NEW_PROCESS_GROUP | createNoWindow}
}
