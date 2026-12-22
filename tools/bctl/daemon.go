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
// Every terminal a daemon starts carries BEAGLE_DAEMON_SOCKET naming THAT daemon (PtyEnvironment.
// SetDaemonSocket), because discovery alone can pick the wrong one: a host that runs a GUI's own
// `--local` daemon AND the `--daemon` another machine's GUI deployed over SSH has both in one runtime
// directory, and the `--local` discovery file wins. Inside the SSH terminal, `bctl <url>` (its
// $BROWSER) then asked a daemon that did not know its BEAGLE_PROCESS_ID, and the sign-in page went
// to the wrong window or to none. The key is not put in the environment: it is read from beside the
// socket, as discovery does, unless BEAGLE_DAEMON_KEY names one.
//
// The runtime directory is derived exactly as the daemon derives it (SocketPathBuilder.GetBaseDir):
// $XDG_RUNTIME_DIR/beagle-term<suffix> when that directory exists, otherwise
// <temp>/beagle-term-<user><suffix>. <suffix> is empty for the default instance and
// "-<name>" for BEAGLETERM_INSTANCE=<name>, so a named instance's daemon is never mistaken for the
// default one's.
func DiscoverDaemon() (DaemonEndpoint, error) {
	if sock := os.Getenv("BEAGLE_DAEMON_SOCKET"); sock != "" {
		if key := os.Getenv("BEAGLE_DAEMON_KEY"); key != "" {
			return DaemonEndpoint{SocketPath: sock, AuthKey: key}, nil
		}
		return withKey(DaemonEndpoint{SocketPath: sock}), nil
	}

	in := currentSocketInputs(currentPathSettings())
	// The discovery file is named after the local-server socket, so a socket name the daemon had to
	// shorten (a long TEMP) shortens the info file too: derive it, never spell it. The natural name
	// in each candidate directory is still tried, for a daemon that bound under other conditions.
	var infoPath string
	var data []byte
	var err error = os.ErrNotExist
	var tried []string
	if p, berr := buildSocketPath("local-server", in); berr == nil {
		tried = append(tried, strings.TrimSuffix(p, ".sock")+".info")
	}
	for _, dir := range socketCandidateDirs(in) {
		tried = append(tried, filepath.Join(dir, "local-server.info"))
	}
	// And where an earlier build's daemon still is, when UID is exported. Not from a directory others could have made.
	for _, dir := range legacyUIDDirs(in, os.Getenv("UID")) {
		if whyNotPrivateDir(dir) == "" {
			tried = append(tried, filepath.Join(dir, "local-server.info"), filepath.Join(dir, shortDigest("local-server")+".info"))
		}
	}
	for _, p := range tried {
		if data, err = os.ReadFile(p); err == nil {
			infoPath = p
			break
		}
	}
	if err != nil {
		infoPath = tried[0]
		// Only a `--local` daemon (the one a GUI spawns on its own machine) writes the discovery file.
		// The daemon a GUI deploys to a WSL/SSH host runs `--daemon`, which binds the well-known
		// session-server socket with its key beside it and writes no info file — so inside a terminal
		// on that host, bctl found nothing and every command needed BEAGLE_DAEMON_SOCKET and
		// BEAGLE_DAEMON_KEY set by hand. A socket that is there is the daemon's own claim; Dial is
		// still the judge of whether anyone listens on it.
		sock, berr := buildSocketPath("session-server", in)
		if berr != nil {
			return DaemonEndpoint{}, berr
		}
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
	// A key file someone else could have written is not the daemon's key: leave it unread, and the connect (which
	// checks the socket's directory the same way) says why.
	if whyNotSecretFile(ep.SocketPath+".key") != "" {
		return ep
	}
	if key, err := os.ReadFile(ep.SocketPath + ".key"); err == nil {
		ep.AuthKey = strings.TrimSpace(string(key))
	}
	return ep
}

// daemonRuntimeDir is this process's natural socket directory (see paths.go).
func daemonRuntimeDir() string {
	return socketBaseDir(currentSocketInputs(currentPathSettings()), false)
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
	client.token = processTokenFor(ep.SocketPath, os.Getenv)
	client.redial = ConnectDaemon
	return client, nil
}

// processTokenFor is the terminal's token when it may be sent to the daemon at socket: only to the
// daemon that started this terminal (BEAGLE_DAEMON_SOCKET names it), or, when nothing names one, to the
// daemon discovery found. Sent nowhere else — it is the terminal's credential, like the socket key.
func processTokenFor(socket string, getenv func(string) string) string {
	token := getenv(ProcessTokenEnv)
	if token == "" {
		return ""
	}
	if own := getenv("BEAGLE_DAEMON_SOCKET"); own != "" && own != socket {
		return ""
	}
	return token
}
