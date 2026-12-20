package main

import (
	"bufio"
	"bytes"
	"fmt"
	"io"
	"net/url"
	"os"
	"os/exec"
	"strings"
	"sync"
)

// A remote host's session-server daemon is reached the way the GUI reaches it: by running the
// daemon's own `--attach` relay on the host (over wsl.exe or ssh) and speaking JSON-RPC over its
// stdin/stdout. The relay authenticates to the daemon with the key file on that host, so nothing
// here handles a key, and nothing needs deploying beyond what the GUI already put there.

// normalizeInstance mirrors BeagleTermPaths.Normalize: the name becomes a path component and lands in
// a socket path, so anything outside [a-z0-9._-] is replaced, ends are trimmed and the length capped.
func normalizeInstance(name string) string {
	name = strings.TrimSpace(name)
	if name == "" {
		return "default"
	}
	var b strings.Builder
	for _, r := range name {
		switch {
		case r >= 'a' && r <= 'z', r >= 'A' && r <= 'Z', r >= '0' && r <= '9', r == '.', r == '_', r == '-':
			b.WriteRune(r)
		case r > 0xFFFF:
			// C# walks UTF-16 code units, so a character outside the BMP is two chars there and becomes
			// two dashes; one dash here named a different instance directory than the GUI's.
			b.WriteString("--")
		default:
			b.WriteByte('-')
		}
	}
	cleaned := strings.ToLower(strings.Trim(b.String(), "-."))
	if cleaned == "" {
		return "default"
	}
	if len(cleaned) > 24 {
		// Trimmed again after the cap, as BeagleTermPaths.Normalize: the result must normalize to itself.
		cleaned = strings.TrimRight(cleaned[:24], "-.")
	}
	return cleaned
}

// hostSpec is a parsed --host value.
type hostSpec struct {
	kind   string // "wsl" or "ssh"
	distro string // wsl: empty for the default distro
	target string // ssh: [user@]host
	port   string // ssh: empty for the user's ssh config / 22
}

// safeToken is what a host, user or distro may contain. It is deliberately narrow: these values reach
// a command line, and one that starts with '-' would be read by ssh or wsl.exe as an option.
func safeToken(s string) bool {
	if s == "" || strings.HasPrefix(s, "-") {
		return false
	}
	for _, r := range s {
		switch {
		case r >= 'a' && r <= 'z', r >= 'A' && r <= 'Z', r >= '0' && r <= '9',
			r == '.', r == '_', r == '-', r == ':', r == '[', r == ']', r == '@', r == '%':
		default:
			return false
		}
	}
	return true
}

// parseHost accepts wsl://[Distro], ssh://[user@]host[:port] and workspace://... (the app's name
// for the same SSH target).
func parseHost(raw string) (hostSpec, error) {
	u, err := url.Parse(raw)
	if err != nil || u.Scheme == "" {
		return hostSpec{}, fmt.Errorf("invalid --host %q (use wsl://[Distro] or ssh://[user@]host[:port])", raw)
	}
	switch u.Scheme {
	case "wsl":
		d := u.Host
		if d != "" && !safeToken(d) {
			return hostSpec{}, fmt.Errorf("invalid WSL distro %q", d)
		}
		return hostSpec{kind: "wsl", distro: d}, nil
	case "ssh", "workspace":
		host := u.Hostname()
		if !safeToken(host) {
			return hostSpec{}, fmt.Errorf("invalid host in %q", raw)
		}
		target := host
		if u.User != nil {
			if user := u.User.Username(); safeToken(user) {
				target = user + "@" + host
			} else {
				return hostSpec{}, fmt.Errorf("invalid user in %q", raw)
			}
		}
		port := u.Port()
		if port != "" && !safeToken(port) {
			return hostSpec{}, fmt.Errorf("invalid port in %q", raw)
		}
		return hostSpec{kind: "ssh", target: target, port: port}, nil
	default:
		return hostSpec{}, fmt.Errorf("unsupported --host scheme %q (use wsl:// or ssh://)", u.Scheme)
	}
}

// relayScript is what runs on the host: the instance's own install directory (the layout
// RemoteHostLayout owns), a self-contained server if one was deployed, else the framework-dependent
// one under dotnet. The instance is pinned with env so a stray BEAGLETERM_INSTANCE in the host's login
// profile cannot send the relay to a different daemon.
func relayScript(instance string) string {
	dir := serverDirNameFor(instance)
	// Two constraints from wsl.exe, which hands the command to an outer shell before sh sees it: no
	// double quotes (stripped), and no variables of our own (expanded to empty by that outer shell,
	// which left a `d=...` assignment useless). $HOME is the same either way, so the path is spelled
	// out each time. A HOME containing a space would break the unquoted paths; no deployed host has one.
	home := `$HOME/` + dir
	// A framework-dependent server needs dotnet, and the script no longer runs under a login shell (see
	// relayCommand), so a dotnet the profile would have put on PATH is looked for where installers put
	// it. PATH is the host's own exported variable, not one of ours, so the wsl.exe rule above holds.
	return `if [ -x ` + home + `/workspace-server ]; then exec env BEAGLETERM_INSTANCE=` + instance + ` ` + relayGlobalization + ` ` + home + `/workspace-server --attach; ` +
		`elif [ -f ` + home + `/BeagleTerm.SessionServer.dll ]; then ` +
		`command -v dotnet >/dev/null 2>&1 || PATH=$PATH:$HOME/.dotnet:/usr/share/dotnet:/usr/lib/dotnet:/usr/local/share/dotnet:/opt/dotnet; ` +
		`exec env BEAGLETERM_INSTANCE=` + instance + ` ` + relayGlobalization + ` dotnet ` + home + `/BeagleTerm.SessionServer.dll --attach; ` +
		`else echo no session server deployed in ` + home + ` - connect once from the app first >&2; exit 3; fi`
}

// relayGlobalization starts the relay without cultures, as the app's own relay does
// (GlobalizationFallback.RelayWord): it only moves bytes, and a host with no ICU ends a .NET
// process that wants one.
const relayGlobalization = `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`

// shellQuote single-quotes s for a POSIX shell.
func shellQuote(s string) string { return "'" + strings.ReplaceAll(s, "'", `'\''`) + "'" }

// relayCommand is the local command that opens the relay: [name, args...].
func relayCommand(h hostSpec, instance string) []string {
	// `sh -c`, not the user's shell: the script is POSIX, and fish/csh would not run it. And not `sh -l`:
	// on a host whose /bin/sh is dash, a bash-only file under /etc/profile.d (sdkman-init.sh, a [[ ]]
	// test) is a syntax error that ends the shell, so the relay never started and the caller read
	// "read response: EOF". The script finds dotnet itself (relayScript).
	remote := "sh -c " + shellQuote(relayScript(instance))
	switch h.kind {
	case "wsl":
		args := []string{"wsl.exe"}
		if h.distro != "" {
			args = append(args, "-d", h.distro)
		}
		// `-e` (--exec): run sh directly, never through the distro's default shell. That outer shell
		// expanded $PATH inside the script before sh parsed it, and a distro that appends the Windows
		// PATH (the dedicated E2E distro does) put `/mnt/c/Program Files (x86)/...` into it unquoted:
		// "sh: 1: Syntax error: "(" unexpected (expecting "fi")", read by the caller as
		// "read response: EOF". The script's no-double-quotes / no-own-variables rules below came from
		// the same outer shell; they are kept, harmlessly, in case a wsl.exe without -e is ever used.
		return append(args, "-e", "sh", "-c", relayScript(instance))
	default:
		args := []string{"ssh", "-o", "BatchMode=yes"}
		if h.port != "" {
			args = append(args, "-p", h.port)
		}
		// `--` keeps a hostile-looking target from being read as an option (safeToken already refuses it).
		return append(args, "--", h.target, remote)
	}
}

// ConnectHost opens the relay to a remote daemon and returns a client speaking over it.
func ConnectHost(raw string) (*Client, error) {
	h, err := parseHost(raw)
	if err != nil {
		return nil, err
	}
	argv := relayCommand(h, normalizeInstance(os.Getenv("BEAGLETERM_INSTANCE")))

	cmd := exec.Command(argv[0], argv[1:]...)
	stdin, err := cmd.StdinPipe()
	if err != nil {
		return nil, err
	}
	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return nil, err
	}
	// The relay's stderr is written by exec's copy goroutine while a failed read builds its hint from it,
	// so it is a locked buffer (a bare bytes.Buffer was a data race).
	stderr := &lockedBuffer{}
	cmd.Stderr = stderr
	if err := cmd.Start(); err != nil {
		return nil, fmt.Errorf("start %s: %w", argv[0], err)
	}

	c := &Client{
		reader:  bufio.NewReader(stdout),
		writer:  bufio.NewWriter(stdin),
		closer:  relayCloser{cmd: cmd, stdin: stdin},
		silence: silenceFromEnv(os.Getenv),
	}
	c.hint = func() string { return strings.TrimSpace(stderr.String()) }
	c.redial = func() (*Client, error) { return ConnectHost(raw) }
	return c, nil
}

// lockedBuffer is a bytes.Buffer safe for one writer and concurrent readers.
type lockedBuffer struct {
	mu  sync.Mutex
	buf bytes.Buffer
}

func (b *lockedBuffer) Write(p []byte) (int, error) {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.Write(p)
}

func (b *lockedBuffer) String() string {
	b.mu.Lock()
	defer b.mu.Unlock()
	return b.buf.String()
}

// relayCloser ends the relay: closing stdin lets it exit; the kill is for one that does not.
type relayCloser struct {
	cmd   *exec.Cmd
	stdin io.Closer
}

func (r relayCloser) Close() error {
	_ = r.stdin.Close()
	if r.cmd.Process != nil {
		_ = r.cmd.Process.Kill()
	}
	_ = r.cmd.Wait()
	return nil
}
