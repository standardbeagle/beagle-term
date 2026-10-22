package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"net"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

// serve accepts one connection and answers each request line with whatever lines reply returns.
func serve(t *testing.T, reply func(req map[string]any) []string) string {
	t.Helper()
	sock := filepath.Join(t.TempDir(), "d.sock")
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
		{"wait still running", "wait", `{"done":false,"state":"running"}`, exitTimedOut},
		{"wait cancelled", "wait", `{"done":true,"state":"cancelled","exitCode":137}`, exitCancelled},
		{"wait with an out-of-range code", "wait", `{"done":true,"state":"exited","exitCode":-1}`, 1},
		{"wait done with no code", "wait", `{"done":true,"state":"exited"}`, 1},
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
	t.Setenv("BEAGLE_DAEMON_SOCKET", "/tmp/x.sock")
	t.Setenv("BEAGLE_DAEMON_KEY", "k")

	ep, err := DiscoverDaemon()
	if err != nil || ep.SocketPath != "/tmp/x.sock" || ep.AuthKey != "k" {
		t.Fatalf("got %+v, %v", ep, err)
	}
}

func TestDiscoverDaemonReadsTheDiscoveryFileAndKey(t *testing.T) {
	runtime := t.TempDir()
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
	runtime := t.TempDir()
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

func TestDiscoverDaemonSaysWhereItLooked(t *testing.T) {
	t.Setenv("BEAGLE_DAEMON_SOCKET", "")
	t.Setenv("XDG_RUNTIME_DIR", t.TempDir())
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
