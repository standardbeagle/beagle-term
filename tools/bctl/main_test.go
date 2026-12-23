package main

import (
	"bufio"
	"encoding/json"
	"net"
	"os"
	"path/filepath"
	"testing"
)

// mockServer creates a Unix socket that responds to JSON-RPC requests.
func mockServer(t *testing.T, handler func(req map[string]any) map[string]any) (socketPath string, cleanup func()) {
	t.Helper()

	dir := shortTempDir(t)
	socketPath = filepath.Join(dir, "control.sock")

	listener, err := net.Listen("unix", socketPath)
	if err != nil {
		t.Fatalf("listen: %v", err)
	}

	done := make(chan struct{})

	go func() {
		defer close(done)
		conn, err := listener.Accept()
		if err != nil {
			return
		}
		defer conn.Close()

		reader := bufio.NewReader(conn)
		writer := bufio.NewWriter(conn)

		for {
			line, err := reader.ReadBytes('\n')
			if err != nil {
				return
			}

			var req map[string]any
			if err := json.Unmarshal(line, &req); err != nil {
				continue
			}

			resp := handler(req)
			data, _ := json.Marshal(resp)
			writer.Write(data)
			writer.WriteString("\n")
			writer.Flush()
		}
	}()

	cleanup = func() {
		listener.Close()
		<-done
	}
	return
}

func TestConnect(t *testing.T) {
	socketPath, cleanup := mockServer(t, func(req map[string]any) map[string]any {
		return map[string]any{
			"jsonrpc": "2.0",
			"id":      req["id"],
			"result":  map[string]any{"authenticated": true},
		}
	})
	defer cleanup()

	client, err := Connect(socketPath)
	if err != nil {
		t.Fatalf("connect: %v", err)
	}
	defer client.Close()

	err = client.Authenticate("test-key")
	if err != nil {
		t.Fatalf("auth: %v", err)
	}
}

func TestCallExec(t *testing.T) {
	socketPath, cleanup := mockServer(t, func(req map[string]any) map[string]any {
		method := req["method"].(string)
		switch method {
		case "auth":
			return map[string]any{
				"jsonrpc": "2.0",
				"id":      req["id"],
				"result":  map[string]any{"authenticated": true},
			}
		case "exec":
			if _, ok := req["params"].(map[string]any); !ok {
				t.Errorf("exec without params: %v", req)
			}
			return map[string]any{
				"jsonrpc": "2.0",
				"id":      req["id"],
				"result": map[string]any{
					"success": true,
					"outputs": []any{
						map[string]any{"content": "hello", "stream": "stdout"},
					},
				},
			}
		}
		return map[string]any{
			"jsonrpc": "2.0",
			"id":      req["id"],
			"error":   map[string]any{"code": -32601, "message": "not found"},
		}
	})
	defer cleanup()

	client, err := Connect(socketPath)
	if err != nil {
		t.Fatalf("connect: %v", err)
	}
	defer client.Close()

	if err := client.Authenticate("test-key"); err != nil {
		t.Fatalf("auth: %v", err)
	}

	result, err := client.Call("exec", map[string]any{"command": "Write-Output hello"})
	if err != nil {
		t.Fatalf("exec: %v", err)
	}

	var resp struct {
		Success bool `json:"success"`
	}
	if err := json.Unmarshal(result, &resp); err != nil {
		t.Fatalf("unmarshal: %v", err)
	}
	if !resp.Success {
		t.Error("expected success=true")
	}
}

func TestCallError(t *testing.T) {
	socketPath, cleanup := mockServer(t, func(req map[string]any) map[string]any {
		return map[string]any{
			"jsonrpc": "2.0",
			"id":      req["id"],
			"error":   map[string]any{"code": -32001, "message": "auth failed"},
		}
	})
	defer cleanup()

	client, err := Connect(socketPath)
	if err != nil {
		t.Fatalf("connect: %v", err)
	}
	defer client.Close()

	_, err = client.Call("auth", map[string]string{"key": "wrong"})
	if err == nil {
		t.Error("expected error for failed auth")
	}
}

func TestDiscover_EnvVars(t *testing.T) {
	// Set env vars
	t.Setenv("BEAGLE_CONTROL_SOCKET", "/work/test.sock")
	t.Setenv("BEAGLE_CONTROL_KEY", "test-key-123")

	socketPath, authKey, err := Discover()
	if err != nil {
		t.Fatalf("discover: %v", err)
	}
	if socketPath != "/work/test.sock" {
		t.Errorf("socketPath = %q, want /work/test.sock", socketPath)
	}
	if authKey != "test-key-123" {
		t.Errorf("authKey = %q, want test-key-123", authKey)
	}
}

func TestDiscover_InfoFile(t *testing.T) {
	dir := t.TempDir()

	// Create info file
	infoDir := filepath.Join(dir, "beagle-term")
	os.MkdirAll(infoDir, 0700)

	info := ControlInfo{
		SocketPath: "/work/from-file.sock",
		AuthKey:    "file-key-456",
		Pid:        12345,
		StartedAt:  "2026-01-01T00:00:00Z",
	}
	data, _ := json.Marshal(info)
	os.WriteFile(filepath.Join(infoDir, "control.json"), data, 0600)

	// Clear env vars and point XDG_STATE_HOME to our temp dir (default instance: control.json at the root)
	t.Setenv("BEAGLETERM_INSTANCE", "")
	t.Setenv("BEAGLE_CONTROL_SOCKET", "")
	t.Setenv("BEAGLE_CONTROL_KEY", "")
	t.Setenv("XDG_STATE_HOME", dir)

	socketPath, authKey, err := Discover()
	if err != nil {
		t.Fatalf("discover: %v", err)
	}
	if socketPath != "/work/from-file.sock" {
		t.Errorf("socketPath = %q, want /work/from-file.sock", socketPath)
	}
	if authKey != "file-key-456" {
		t.Errorf("authKey = %q, want file-key-456", authKey)
	}
}

func TestParseFlagsAndArgs(t *testing.T) {
	tests := []struct {
		name     string
		args     []string
		wantArgs []string
		pretty   bool
		session  string
	}{
		{"no flags", []string{"hello"}, []string{"hello"}, false, ""},
		{"pretty", []string{"--pretty", "hello"}, []string{"hello"}, true, ""},
		{"session", []string{"--session", "abc", "hello"}, []string{"hello"}, false, "abc"},
		{"session=", []string{"--session=abc", "hello"}, []string{"hello"}, false, "abc"},
		{"all", []string{"--pretty", "--session", "xyz", "cmd", "arg"}, []string{"cmd", "arg"}, true, "xyz"},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			remaining, pretty, session := parseFlagsAndArgs(tt.args)
			if pretty != tt.pretty {
				t.Errorf("pretty = %v, want %v", pretty, tt.pretty)
			}
			if session != tt.session {
				t.Errorf("session = %q, want %q", session, tt.session)
			}
			if len(remaining) != len(tt.wantArgs) {
				t.Errorf("remaining = %v, want %v", remaining, tt.wantArgs)
			}
		})
	}
}
