package main

import (
	"fmt"
	"net"
	"path/filepath"
)

// A socket path, or a discovery file naming one, is not taken at its word: the daemon refuses to bind in a
// directory that is not private (PrivateDirectory.EnsureSocketDirectory), and bctl refuses to connect to one,
// because without XDG_RUNTIME_DIR that directory is a predictable name in the shared temp directory and another
// user who made it first would be sent the socket key, a terminal's token and everything after them.
// This is the Go side of LocalDaemonProof.WhyNotSafeToConnect / WhyNotSamePeer; keep the rules in step.

// errUnsafeSocket is what a refusal wraps, so a caller can tell it from "nobody is listening".
var errUnsafeSocket = fmt.Errorf("refused an unsafe session socket")

// checkedDial connects to socketPath only after whyNotSafeToConnect passes, and keeps the connection only when the
// kernel says its listener runs as this user (where the kernel can say: whyNotSamePeer).
func checkedDial(socketPath string) (net.Conn, error) {
	if why := whyNotSafeToConnect(socketPath); why != "" {
		return nil, fmt.Errorf("%w %s: %s", errUnsafeSocket, socketPath, why)
	}
	conn, err := net.Dial("unix", socketPath)
	if err != nil {
		return nil, err
	}
	if why := whyNotSamePeer(conn, socketPath); why != "" {
		conn.Close()
		return nil, fmt.Errorf("%w %s: %s", errUnsafeSocket, socketPath, why)
	}
	return conn, nil
}

// configuredRuntimeRoot is the user's own 'runtime' setting, the one directory allowed to be a link or 0755
// (owned, not writable by others), as the daemon allows it.
func configuredRuntimeRoot() string {
	root := currentSocketInputs(currentPathSettings()).RuntimeRoot
	if root == "" {
		return ""
	}
	if abs, err := filepath.Abs(root); err == nil {
		return filepath.Clean(abs)
	}
	return filepath.Clean(root)
}
