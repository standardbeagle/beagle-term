package main

import (
	"fmt"
	"os"
	"path/filepath"
	"strings"
)

// The session-server daemon is the source of truth for running work, and it outlives the GUI. The GUI's
// control socket (control.go) dies with the window, so anything that must still work with the GUI
// closed — listing operations, waiting for one, cancelling it — talks to the daemon directly.

// DaemonEndpoint is where a session-server daemon listens and the key it wants, if any.
type DaemonEndpoint struct {
	SocketPath string
	AuthKey    string // empty for a local daemon: it relies on its owner-only socket
}

// DiscoverDaemon finds the daemon for this user and instance.
// Priority: BEAGLE_DAEMON_SOCKET (+ BEAGLE_DAEMON_KEY) > the daemon's own discovery file.
//
// The runtime directory is derived exactly as the daemon derives it (SocketPathBuilder.GetBaseDir):
// $XDG_RUNTIME_DIR/beagle-term<suffix> when that directory exists, otherwise
// <temp>/beagle-term-<UID|user><suffix>. <suffix> is empty for the default instance and
// "-<name>" for BEAGLETERM_INSTANCE=<name>, so a named instance's daemon is never mistaken for the
// default one's.
func DiscoverDaemon() (DaemonEndpoint, error) {
	if sock := os.Getenv("BEAGLE_DAEMON_SOCKET"); sock != "" {
		return DaemonEndpoint{SocketPath: sock, AuthKey: os.Getenv("BEAGLE_DAEMON_KEY")}, nil
	}

	dir := daemonRuntimeDir()
	infoPath := filepath.Join(dir, "local-server.info")
	data, err := os.ReadFile(infoPath)
	if err != nil {
		// Only a `--local` daemon (the one a GUI spawns on its own machine) writes the discovery file.
		// The daemon a GUI deploys to a WSL/SSH host runs `--daemon`, which binds the well-known
		// session-server socket with its key beside it and writes no info file — so inside a terminal
		// on that host, beaglectl found nothing and every command needed BEAGLE_DAEMON_SOCKET and
		// BEAGLE_DAEMON_KEY set by hand. A socket that is there is the daemon's own claim; Dial is
		// still the judge of whether anyone listens on it.
		sock := filepath.Join(dir, "session-server.sock")
		if st, serr := os.Stat(sock); serr == nil && st.Mode()&os.ModeSocket != 0 {
			return withKey(DaemonEndpoint{SocketPath: sock}), nil
		}
		return DaemonEndpoint{}, fmt.Errorf("no running session server found (checked BEAGLE_DAEMON_SOCKET, %s and %s): %w", infoPath, sock, err)
	}

	// First line is the socket path; the PID and start time follow. The path is trusted only as far as
	// connecting to it: a stale file names a socket nobody is listening on, and Dial says so.
	sock := strings.TrimSpace(strings.SplitN(strings.ReplaceAll(string(data), "\r\n", "\n"), "\n", 2)[0])
	if sock == "" {
		return DaemonEndpoint{}, fmt.Errorf("empty discovery file %s", infoPath)
	}

	return withKey(DaemonEndpoint{SocketPath: sock}), nil
}

// withKey reads the key a daemon keeps beside its socket, if it keeps one.
func withKey(ep DaemonEndpoint) DaemonEndpoint {
	if key, err := os.ReadFile(ep.SocketPath + ".key"); err == nil {
		ep.AuthKey = strings.TrimSpace(string(key))
	}
	return ep
}

func daemonRuntimeDir() string {
	suffix := ""
	if name := normalizeInstance(os.Getenv("BEAGLETERM_INSTANCE")); name != "default" {
		suffix = "-" + name
	}

	if xdg := os.Getenv("XDG_RUNTIME_DIR"); xdg != "" {
		if st, err := os.Stat(xdg); err == nil && st.IsDir() {
			return filepath.Join(xdg, "beagle-term"+suffix)
		}
	}

	uid := os.Getenv("UID")
	if uid == "" {
		uid = os.Getenv("USERNAME")
	}
	if uid == "" {
		uid = os.Getenv("USER")
	}
	return filepath.Join(os.TempDir(), "beagle-term-"+uid+suffix)
}

// ConnectDaemon discovers the daemon, connects, and authenticates when it asked for a key.
func ConnectDaemon() (*Client, error) {
	ep, err := DiscoverDaemon()
	if err != nil {
		return nil, err
	}

	client, err := Connect(ep.SocketPath)
	if err != nil {
		return nil, err
	}

	if ep.AuthKey != "" {
		if err := client.Authenticate(ep.AuthKey); err != nil {
			client.Close()
			return nil, err
		}
	}
	return client, nil
}
