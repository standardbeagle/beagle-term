package main

import "syscall"

// peerUID is the uid of the process on the other end of a connected Unix socket (SO_PEERCRED).
func peerUID(fd int) (int, bool) {
	cred, err := syscall.GetsockoptUcred(fd, syscall.SOL_SOCKET, syscall.SO_PEERCRED)
	if err != nil {
		return -1, false
	}
	return int(cred.Uid), true
}
