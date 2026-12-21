//go:build !windows

package main

import (
	"fmt"
	"net"
	"os"
	"path/filepath"
	"syscall"
)

// whyNotSafeToConnect is "" when socketPath's directory is private (not a link, this user's, mode 0700; the
// configured runtime root: this user's and not writable by others) and the socket is this user's and not a link.
// Otherwise it says which of those failed.
func whyNotSafeToConnect(socketPath string) string {
	abs, err := filepath.Abs(socketPath)
	if err != nil {
		return fmt.Sprintf("cannot resolve %s", socketPath)
	}
	if why := whyNotPrivateDir(filepath.Dir(abs)); why != "" {
		return why
	}
	return whyNotOwnedEntry(abs, true)
}

func whyNotPrivateDir(dir string) string {
	st, err := os.Lstat(dir)
	if err != nil {
		return fmt.Sprintf("cannot read %s (%v)", dir, err)
	}
	configured := configuredRuntimeRoot() == filepath.Clean(dir)
	if st.Mode()&os.ModeSymlink != 0 {
		if !configured {
			return fmt.Sprintf("%s is a symbolic link", dir)
		}
		if st, err = os.Stat(dir); err != nil {
			return fmt.Sprintf("cannot read %s (%v)", dir, err)
		}
	}
	if !st.IsDir() {
		return fmt.Sprintf("%s is not a directory", dir)
	}
	sys, ok := st.Sys().(*syscall.Stat_t)
	if !ok {
		return fmt.Sprintf("cannot tell who owns %s", dir)
	}
	if int(sys.Uid) != os.Geteuid() {
		return fmt.Sprintf("%s belongs to uid %d, not this user", dir, sys.Uid)
	}
	perm := st.Mode().Perm()
	if configured {
		if perm&0o022 != 0 {
			return fmt.Sprintf("%s is writable by others (mode %04o)", dir, perm)
		}
		return ""
	}
	if perm != 0o700 {
		return fmt.Sprintf("%s is mode %04o, not 0700", dir, perm)
	}
	return ""
}

// whyNotOwnedEntry is "" when path is this user's and not a link (and, with socket, a socket).
func whyNotOwnedEntry(path string, socket bool) string {
	st, err := os.Lstat(path)
	if err != nil {
		return fmt.Sprintf("cannot read %s (%v)", path, err)
	}
	if st.Mode()&os.ModeSymlink != 0 {
		return fmt.Sprintf("%s is a symbolic link", path)
	}
	if socket && st.Mode()&os.ModeSocket == 0 {
		return fmt.Sprintf("%s is not a socket", path)
	}
	sys, ok := st.Sys().(*syscall.Stat_t)
	if !ok {
		return fmt.Sprintf("cannot tell who owns %s", path)
	}
	if int(sys.Uid) != os.Geteuid() {
		return fmt.Sprintf("%s belongs to uid %d, not this user", path, sys.Uid)
	}
	return ""
}

// whyNotSecretFile is "" when a file holding a key is this user's, not a link, and readable by nobody else.
func whyNotSecretFile(path string) string {
	if why := whyNotOwnedEntry(path, false); why != "" {
		return why
	}
	st, err := os.Lstat(path)
	if err != nil {
		return fmt.Sprintf("cannot read %s (%v)", path, err)
	}
	if perm := st.Mode().Perm(); perm&0o077 != 0 {
		return fmt.Sprintf("%s is readable or writable by others (mode %04o)", path, perm)
	}
	return ""
}

// whyNotSamePeer is "" when the kernel says the listener behind conn runs as this user.
func whyNotSamePeer(conn net.Conn, socketPath string) string {
	uc, ok := conn.(*net.UnixConn)
	if !ok {
		return fmt.Sprintf("%s is not a Unix socket connection", socketPath)
	}
	raw, err := uc.SyscallConn()
	if err != nil {
		return fmt.Sprintf("the kernel did not say who listens on %s", socketPath)
	}
	uid, known := -1, false
	_ = raw.Control(func(fd uintptr) { uid, known = peerUID(int(fd)) })
	if !known {
		return fmt.Sprintf("the kernel did not say who listens on %s", socketPath)
	}
	if uid != os.Geteuid() {
		return fmt.Sprintf("the process listening on %s runs as another user", socketPath)
	}
	return ""
}
