package main

import (
	"syscall"
	"unsafe"
)

// peerUID is the uid of the process on the other end of a connected Unix socket: LOCAL_PEERCRED (SOL_LOCAL 0,
// option 1) fills a struct xucred, whose cr_uid follows a 4-byte cr_version.
func peerUID(fd int) (int, bool) {
	var buf [76]byte
	size := uint32(len(buf))
	_, _, errno := syscall.Syscall6(syscall.SYS_GETSOCKOPT, uintptr(fd), 0, 1,
		uintptr(unsafe.Pointer(&buf[0])), uintptr(unsafe.Pointer(&size)), 0)
	if errno != 0 || size < 8 {
		return -1, false
	}
	return int(*(*uint32)(unsafe.Pointer(&buf[4]))), true
}
