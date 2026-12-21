//go:build !windows && !linux && !darwin

package main

// peerUID: this platform has no peer-credential call bctl knows, so the connection is refused (whyNotSamePeer).
func peerUID(fd int) (int, bool) { return -1, false }
