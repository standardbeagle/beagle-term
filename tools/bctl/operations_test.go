package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"net"
	"os"
	"path/filepath"
	"regexp"
	"slices"
	"strings"
	"testing"
)

// serve accepts one connection and answers each request line with whatever lines reply returns.
func serve(t *testing.T, reply func(req map[string]any) []string) string {
	t.Helper()
	sock := filepath.Join(shortTempDir(t), "d.sock")
	l, err := net.Listen("unix", sock)
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	t.Cleanup(func() { l.Close() })
	go func() {
		conn, err := l.Accept()
		if err != nil {
			return
		}
		defer conn.Close()
		r := bufio.NewReader(conn)
		for {
			line, err := r.ReadBytes('\n')
			if err != nil {
				return
			}
			var req map[string]any
			if json.Unmarshal(line, &req) != nil {
				continue
			}
			for _, out := range reply(req) {
				conn.Write([]byte(out + "\n"))
			}
		}
	}()
	return sock
}

// A long operation.wait is kept alive by "$/progress" heartbeats. They carry no id of ours, and the
// client used to take the first line it read as the answer.
func TestCallSkipsHeartbeatsAndForeignReplies(t *testing.T) {
	sock := serve(t, func(req map[string]any) []string {
		id := req["id"]
		b, _ := json.Marshal(id)
		return []string{
			`{"jsonrpc":"2.0","method":"$/progress","params":{"id":` + string(b) + `}}`,
			`{"jsonrpc":"2.0","id":99999,"result":{"wrong":true}}`,
			`{"jsonrpc":"2.0","method":"$/progress","params":{}}`,
			`{"jsonrpc":"2.0","id":` + string(b) + `,"result":{"done":true}}`,
		}
	})
	c, err := Connect(sock)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()

	res, err := c.Call("operation.wait", map[string]any{"operationId": "op-1"})
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(res), `"done":true`) {
		t.Fatalf("took the wrong line as the reply: %s", res)
	}
}

func TestCallSurfacesTheErrorReason(t *testing.T) {
	sock := serve(t, func(req map[string]any) []string {
		b, _ := json.Marshal(req["id"])
		return []string{`{"jsonrpc":"2.0","id":` + string(b) +
			`,"error":{"code":-32602,"message":"Operation 'op-x' not found","data":{"reason":"not-found"}}}`}
	})
	c, _ := Connect(sock)
	defer c.Close()

	_, err := c.Call("operation.get", map[string]any{"operationId": "op-x"})

	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		t.Fatalf("want *RPCError, got %T: %v", err, err)
	}
	if rpcErr.Reason() != "not-found" {
		t.Fatalf("reason = %q", rpcErr.Reason())
	}
}

func TestOpExitStatus(t *testing.T) {
	cases := []struct {
		name, sub, json string
		want            int
	}{
		{"wait mirrors a zero exit", "wait", `{"done":true,"state":"exited","exitCode":0}`, 0},
		{"wait mirrors a failing exit", "wait", `{"done":true,"state":"exited","exitCode":3}`, 3},
		{"wait mirrors a program ended by a signal", "wait", `{"done":true,"state":"exited","exitCode":137}`, 137},
		{"wait still running", "wait", `{"done":false,"state":"running"}`, exitTimedOut},
		{"wait cancelled", "wait", `{"done":true,"state":"cancelled","exitCode":137}`, exitCancelled},
		{"wait with an out-of-range code", "wait", `{"done":true,"state":"exited","exitCode":-1}`, 1},
		{"wait done with no code", "wait", `{"done":true,"state":"exited"}`, 1},
		{"wait cut off by a server stop", "wait", `{"done":true,"state":"cut-off","exitCode":null}`, exitCutOff},
		{"wait done in a state this bctl does not know", "wait", `{"done":true,"state":"some-new-state","exitCode":4}`, 4},
		{"get is success when cut off", "get", `{"done":true,"state":"cut-off"}`, 0},
		{"get is success whatever the outcome", "get", `{"done":true,"state":"exited","exitCode":9}`, 0},
		{"cancel is success once asked", "cancel", `{"done":false,"state":"running"}`, 0},
	}
	for _, c := range cases {
		t.Run(c.name, func(t *testing.T) {
			if got := opExitStatus(c.sub, json.RawMessage(c.json)); got != c.want {
				t.Fatalf("got %d, want %d", got, c.want)
			}
		})
	}
}

// A cut-off operation is told apart from every other end by its exit code, and is worded as what happened to the
// server, never as a failure of the command.
func TestCutOffText(t *testing.T) {
	for _, taken := range []int{0, 1, 75, exitTimedOut, exitNotFound, exitCancelled} {
		if exitCutOff == taken {
			t.Fatalf("exit code %d already means something else", taken)
		}
	}
	got := cutOffText(json.RawMessage(`{"operationId":"op-7","state":"cut-off","done":true,"exitCode":null,"note":"Start it again with: bctl op start -- make test\u001b"}`))
	for _, want := range []string{"The session server stopped while op-7 ran", "NOT run again", "bctl op start -- make test"} {
		if !strings.Contains(got, want) {
			t.Errorf("lacks %q: %s", want, got)
		}
	}
	if strings.Contains(strings.ToLower(got), "fail") || strings.Contains(got, "\x1b") {
		t.Errorf("reads as a failure, or passes control characters on: %q", got)
	}
	if got := cutOffText(json.RawMessage(`{"operationId":"op-7","state":"cut-off"}`)); !strings.Contains(got, "bctl op start") {
		t.Errorf("without a note it must still say how to start it again: %s", got)
	}
	for _, other := range []string{`{"state":"exited","done":true,"exitCode":3}`, `{"state":"running"}`, `{"state":"some-new-state","note":"x"}`, `[]`} {
		if got := cutOffText(json.RawMessage(other)); got != "" {
			t.Errorf("%s: got %q", other, got)
		}
	}
}

func TestOpUnknownReasonIsSaidOnlyWhereTheResultIsNotKnown(t *testing.T) {
	unknown := `{"done":true,"state":"exited","exitCode":null,"outcome":{"outcome":"unknown","reason":"why"}}`
	if got := opUnknownReason("wait", json.RawMessage(unknown)); got != "why" {
		t.Fatalf("got %q", got)
	}
	for _, known := range []string{`{"done":true,"state":"exited","exitCode":3,"outcome":{"outcome":"failed-verdict","reason":null}}`, `{"done":false}`} {
		if got := opUnknownReason("wait", json.RawMessage(known)); got != "" {
			t.Fatalf("got %q for %s", got, known)
		}
	}
}

func TestTakeOpFlags(t *testing.T) {
	timeout, force, rest := takeOpFlags([]string{"op-1", "--timeout", "2.5", "--force", "client-7", "--running"})
	if timeout != 2.5 || force != "client-7" || len(rest) != 1 || rest[0] != "op-1" {
		t.Fatalf("got %v %q %v", timeout, force, rest)
	}
	if timeout, _, _ := takeOpFlags([]string{"op-1"}); timeout != -1 {
		t.Fatalf("absent --timeout must be -1, got %v", timeout)
	}
}

func TestDiscoverDaemonPrefersTheEnvironment(t *testing.T) {
	t.Setenv("BEAGLE_DAEMON_SOCKET", "/work/x.sock")
	t.Setenv("BEAGLE_DAEMON_KEY", "k")

	ep, err := DiscoverDaemon()
	if err != nil || ep.SocketPath != "/work/x.sock" || ep.AuthKey != "k" {
		t.Fatalf("got %+v, %v", ep, err)
	}
}

// A terminal's own daemon (BEAGLE_DAEMON_SOCKET, set by the daemon that started it) outranks a
// discovery file naming another daemon, and its key is read from beside its socket.
func TestDiscoverDaemonEnvironmentSocketReadsTheKeyBesideIt(t *testing.T) {
	runtime := shortTempDir(t)
	t.Setenv("XDG_RUNTIME_DIR", runtime)
	t.Setenv("BEAGLETERM_INSTANCE", "")
	t.Setenv("BEAGLE_DAEMON_KEY", "")
	dir := filepath.Join(runtime, "beagle-term")
	os.MkdirAll(dir, 0o700)
	os.WriteFile(filepath.Join(dir, "local-server.info"), []byte(filepath.Join(dir, "local-server.sock")+"\n1\n2"), 0o600)
	sock := filepath.Join(dir, "session-server.sock")
	os.WriteFile(sock+".key", []byte("daemon-key\n"), 0o600)
	t.Setenv("BEAGLE_DAEMON_SOCKET", sock)

	ep, err := DiscoverDaemon()
	if err != nil || ep.SocketPath != sock || ep.AuthKey != "daemon-key" {
		t.Fatalf("got %+v, %v", ep, err)
	}
}

func TestDiscoverDaemonReadsTheDiscoveryFileAndKey(t *testing.T) {
	runtime := shortTempDir(t)
	t.Setenv("BEAGLE_DAEMON_SOCKET", "")
	t.Setenv("XDG_RUNTIME_DIR", runtime)
	t.Setenv("BEAGLETERM_INSTANCE", "")

	dir := filepath.Join(runtime, "beagle-term")
	os.MkdirAll(dir, 0o700)
	sock := filepath.Join(dir, "session-server.sock")
	// CRLF on purpose: the daemon writes with the platform's line endings in places.
	os.WriteFile(filepath.Join(dir, "local-server.info"), []byte(sock+"\r\n1234\r\n99"), 0o600)
	os.WriteFile(sock+".key", []byte("secret\n"), 0o600)

	ep, err := DiscoverDaemon()
	if err != nil {
		t.Fatal(err)
	}
	if ep.SocketPath != sock || ep.AuthKey != "secret" {
		t.Fatalf("got %+v", ep)
	}
}

func TestNamedInstanceUsesItsOwnDirectory(t *testing.T) {
	runtime := shortTempDir(t)
	t.Setenv("XDG_RUNTIME_DIR", runtime)

	t.Setenv("BEAGLETERM_INSTANCE", "")
	def := daemonRuntimeDir()
	t.Setenv("BEAGLETERM_INSTANCE", "dev")
	dev := daemonRuntimeDir()
	t.Setenv("BEAGLETERM_INSTANCE", "default")
	explicitDefault := daemonRuntimeDir()

	if def == dev {
		t.Fatalf("a named instance must not resolve to the default directory: %s", dev)
	}
	if filepath.Base(dev) != "beagle-term-dev" {
		t.Fatalf("dev dir = %s", dev)
	}
	if explicitDefault != def {
		t.Fatalf("instance 'default' must be the default directory: %s vs %s", explicitDefault, def)
	}
}

func TestDiscoverDaemonFindsAHostDaemonByItsWellKnownSocket(t *testing.T) {
	// A WSL/SSH host's daemon runs --daemon: a session-server socket and key, no local-server.info.
	// A short directory, as a real runtime dir is: t.TempDir() is too long for a socket path, and
	// the daemon (and so discovery) refuses one that does not fit.
	runtime := shortTempDir(t)
	var err error
	t.Setenv("BEAGLE_DAEMON_SOCKET", "")
	t.Setenv("XDG_RUNTIME_DIR", runtime)
	t.Setenv("BEAGLETERM_INSTANCE", "")

	dir := filepath.Join(runtime, "beagle-term")
	os.MkdirAll(dir, 0o700)
	sock := filepath.Join(dir, "session-server.sock")
	l, lerr := net.Listen("unix", sock)
	if lerr != nil {
		err = lerr
		t.Skipf("unix sockets unavailable: %v", err)
	}
	defer l.Close()
	os.WriteFile(sock+".key", []byte("hostkey\n"), 0o600)

	ep, err := DiscoverDaemon()
	if err != nil || ep.SocketPath != sock || ep.AuthKey != "hostkey" {
		t.Fatalf("got %+v, %v", ep, err)
	}
}

func TestDiscoverDaemonSaysWhereItLooked(t *testing.T) {
	t.Setenv("BEAGLE_DAEMON_SOCKET", "")
	t.Setenv("XDG_RUNTIME_DIR", shortTempDir(t))
	t.Setenv("BEAGLETERM_INSTANCE", "")

	_, err := DiscoverDaemon()
	if err == nil || !strings.Contains(err.Error(), "local-server.info") {
		t.Fatalf("error should name the file it checked: %v", err)
	}
}

func TestHolderOfReadsTheRefusal(t *testing.T) {
	err := &RPCError{Code: -32602, Message: "Refused", Data: json.RawMessage(`{"holderClientId":"abc123"}`)}
	if got := holderOf(err); got != "abc123" {
		t.Fatalf("got %q", got)
	}
	if holderOf(&RPCError{Data: json.RawMessage(`{"reason":"not-found"}`)}) != "" {
		t.Fatal("an unrelated error must not look like a holder refusal")
	}
	if holderOf(errors.New("plain")) != "" {
		t.Fatal("a non-RPC error has no holder")
	}
}

func TestParseStartArgs(t *testing.T) {
	o, err := parseStartArgs([]string{"--cwd", "/work/x", "--wait", "--timeout", "5", "--", "make", "-j4", "--wait"})
	if err != nil {
		t.Fatal(err)
	}
	if o.cwd != "/work/x" || !o.wait || o.timeoutSec != 5 {
		t.Fatalf("flags: %+v", o)
	}
	// Flags after -- belong to the command, even ones that look like ours.
	if len(o.command) != 3 || o.command[2] != "--wait" {
		t.Fatalf("command: %v", o.command)
	}
	for _, bad := range [][]string{{}, {"--wait"}, {"--"}, {"make"}, {"--timeout", "x", "--", "a"}} {
		if _, err := parseStartArgs(bad); err == nil {
			t.Fatalf("expected an error for %v", bad)
		}
	}
}

func TestParseHost(t *testing.T) {
	cases := []struct {
		in   string
		want hostSpec
	}{
		{"wsl://", hostSpec{kind: "wsl"}},
		{"wsl://Ubuntu-24.04", hostSpec{kind: "wsl", distro: "Ubuntu-24.04"}},
		{"ssh://me@box.example:2222", hostSpec{kind: "ssh", target: "me@box.example", port: "2222"}},
		{"workspace://box", hostSpec{kind: "ssh", target: "box"}},
	}
	for _, c := range cases {
		got, err := parseHost(c.in)
		if err != nil || got != c.want {
			t.Errorf("%s: got %+v, %v; want %+v", c.in, got, err, c.want)
		}
	}
	// Anything that could be read as an option, or carries shell syntax, never reaches a command line.
	for _, bad := range []string{"", "box", "ftp://x", "ssh://-oProxyCommand=x", "ssh://a b@host", "ssh://host:22;rm", "wsl://-d", "ssh://u;x@host"} {
		if _, err := parseHost(bad); err == nil {
			t.Errorf("%q should be refused", bad)
		}
	}
}

func TestRelayCommandPinsTheInstanceAndQuotesTheScript(t *testing.T) {
	argv := relayCommand(hostSpec{kind: "ssh", target: "me@box", port: "2222"}, "dev")
	if argv[0] != "ssh" || argv[len(argv)-3] != "--" || argv[len(argv)-2] != "me@box" {
		t.Fatalf("argv: %v", argv)
	}
	remote := argv[len(argv)-1]
	if !strings.HasPrefix(remote, "sh -c '") || !strings.Contains(remote, "BEAGLETERM_INSTANCE=dev") ||
		!strings.Contains(remote, ".beagle-term-dev") {
		t.Fatalf("remote command: %s", remote)
	}
	w := relayCommand(hostSpec{kind: "wsl", distro: "beagle-e2e"}, "default")
	if w[0] != "wsl.exe" || w[1] != "-d" || w[2] != "beagle-e2e" || !strings.Contains(w[len(w)-1], `$HOME/.beagle-term/workspace-server`) {
		t.Fatalf("wsl argv: %v", w)
	}
}

func TestWslRelayExecsShWithoutTheDistrosShell(t *testing.T) {
	// Through the default shell, $PATH in the script was expanded before sh parsed it, and a
	// Windows PATH appended by the distro carries "(x86)": a syntax error, and an EOF for the caller.
	w := relayCommand(hostSpec{kind: "wsl", distro: "beagle-e2e"}, "e2e")
	i := slices.Index(w, "-e")
	if i < 0 || i+2 >= len(w) || w[i+1] != "sh" || w[i+2] != "-c" || slices.Contains(w, "--") {
		t.Fatalf("wsl relay must be `wsl.exe [-d D] -e sh -c <script>`: %v", w)
	}
}

func TestTakeHostFlagLeavesTheStartedCommandAlone(t *testing.T) {
	host, rest := takeHostFlag([]string{"--host", "wsl://", "--cwd", "/x", "--", "tool", "--host", "other"})
	if host != "wsl://" {
		t.Fatalf("host %q", host)
	}
	want := []string{"--cwd", "/x", "--", "tool", "--host", "other"}
	if strings.Join(rest, "|") != strings.Join(want, "|") {
		t.Fatalf("rest %v", rest)
	}
}

func TestRelayRunsWithoutALoginShell(t *testing.T) {
	// A login sh sources /etc/profile.d, and under dash one bash-only file there ends the shell.
	for _, h := range []hostSpec{{kind: "ssh", target: "box"}, {kind: "wsl"}} {
		for _, a := range relayCommand(h, "default") {
			if a == "-lc" || strings.HasPrefix(a, "sh -lc") {
				t.Fatalf("%s relay uses a login shell: %v", h.kind, relayCommand(h, "default"))
			}
		}
	}
	if !strings.Contains(relayScript("default"), "$HOME/.dotnet") {
		t.Fatal("a framework-dependent relay must look for dotnet where installers put it")
	}
}

func TestRelayScriptHasNoDoubleQuotes(t *testing.T) {
	// wsl.exe strips them from its command line; a script that needs one silently misbehaves there.
	if strings.Contains(relayScript("e2e"), `"`) {
		t.Fatal("relay script must not contain double quotes")
	}
}

func TestRelayScriptDefinesNoVariables(t *testing.T) {
	// wsl.exe's outer shell expands $name before sh runs, so an assignment in the script is lost.
	if regexp.MustCompile(`\b[a-z_]+=\$`).MatchString(relayScript("e2e")) {
		t.Fatal("relay script must not assign variables")
	}
}

func TestFlagValueReadsBothSpellings(t *testing.T) {
	if got := flagValue([]string{"--state", "needs-input"}, "--state"); got != "needs-input" {
		t.Fatalf("space form: %q", got)
	}
	if got := flagValue([]string{"--evidence=ok? yes"}, "--evidence"); got != "ok? yes" {
		t.Fatalf("equals form: %q", got)
	}
	if got := flagValue([]string{"--state"}, "--state"); got != "" {
		t.Fatalf("flag with no value must read as absent, got %q", got)
	}
}

// One formatter for every refusal, CLI and MCP alike: the override is offered only for an agent's hold
// and only before a force was given; a user-held refusal never carries a ready-made override; an
// unknown target exits 125.
func TestRefusalTextIsOneRuleForEverySurface(t *testing.T) {
	hint := func(h string) string { return "OVERRIDE(" + h + ")" }
	agent := &RPCError{Code: -32001, Message: "Refused", Data: json.RawMessage(`{"holderClientId":"c-9"}`)}
	if text, code := refusalText(agent, "", hint); code != 1 || !strings.Contains(text, "OVERRIDE(c-9)") || strings.Contains(text, "rpc error") {
		t.Fatalf("agent hold: %d %q", code, text)
	}
	// Forced, and still held (by someone new): the hint is not repeated.
	if text, _ := refusalText(agent, "c-1", hint); strings.Contains(text, "OVERRIDE") {
		t.Fatalf("a forced call must not be offered another override: %q", text)
	}
	user := &RPCError{Message: "The user's window holds this terminal", Data: json.RawMessage(`{"heldBy":"user"}`)}
	if text, code := refusalText(user, "", hint); code != 1 || strings.Contains(text, "OVERRIDE") || !strings.Contains(text, "Ask the user") {
		t.Fatalf("user hold: %d %q", code, text)
	}
	gone := &RPCError{Message: "No such operation", Data: json.RawMessage(`{"reason":"not-found"}`)}
	if text, code := refusalText(gone, "", hint); code != exitNotFound || text != "No such operation" {
		t.Fatalf("not found: %d %q", code, text)
	}
}

func TestOpFlagsWithoutAValueAreAnErrorNotAnOperationID(t *testing.T) {
	for _, args := range [][]string{{"--timeout"}, {"op-1", "--force"}, {"op-1", "--timeout", "soon"}} {
		if _, _, rest, err := parseOpFlags(args); err == nil {
			t.Errorf("%v: accepted, rest %v", args, rest)
		}
	}
	if _, force, rest, err := parseOpFlags([]string{"op-1", "--force=x"}); err != nil || force != "" || len(rest) != 2 {
		t.Fatalf("unknown spellings stay positional: %q %v %v", force, rest, err)
	}
}
