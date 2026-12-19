package main

import (
	"bufio"
	"encoding/json"
	"net"
	"strings"
	"testing"
	"time"
)

// pipeClient is a Client over an in-memory connection whose far end the test drives line by line.
func pipeClient(t *testing.T, silence time.Duration) (*Client, *bufio.Reader, net.Conn) {
	t.Helper()
	near, far := net.Pipe()
	t.Cleanup(func() { near.Close(); far.Close() })
	return &Client{closer: near, reader: bufio.NewReader(near), writer: bufio.NewWriter(near), silence: silence},
		bufio.NewReader(far), far
}

// A daemon that stops answering fails the call after the silence window instead of hanging it.
func TestCallGivesUpOnASilentDaemon(t *testing.T) {
	c, req, _ := pipeClient(t, 150*time.Millisecond)
	go func() { _, _ = req.ReadBytes('\n') }() // read the request, never answer
	done := make(chan error, 1)
	go func() { _, err := c.Call("operation.wait", nil); done <- err }()
	select {
	case err := <-done:
		if err == nil || !strings.Contains(err.Error(), "sent nothing") || !strings.Contains(err.Error(), SilenceEnv) {
			t.Fatalf("got %v", err)
		}
	case <-time.After(10 * time.Second):
		t.Fatal("a silent daemon hung the call")
	}
}

// Heartbeats reset the window: a request answered after several windows' worth of $/progress succeeds.
func TestCallSurvivesALongRequestThatHeartbeats(t *testing.T) {
	c, req, far := pipeClient(t, 200*time.Millisecond)
	go func() {
		line, _ := req.ReadBytes('\n')
		var r struct {
			ID int64 `json:"id"`
		}
		_ = json.Unmarshal(line, &r)
		for i := 0; i < 6; i++ { // 6 x 100ms = three silence windows in all
			time.Sleep(100 * time.Millisecond)
			_, _ = far.Write([]byte(`{"jsonrpc":"2.0","method":"$/progress","params":{"elapsedMs":1}}` + "\n"))
		}
		b, _ := json.Marshal(map[string]any{"jsonrpc": "2.0", "id": r.ID, "result": map[string]any{"ok": true}})
		_, _ = far.Write(append(b, '\n'))
	}()
	res, err := c.Call("operation.wait", nil)
	if err != nil || !strings.Contains(string(res), "ok") {
		t.Fatalf("%s %v", res, err)
	}
}

func TestSilenceFromEnv(t *testing.T) {
	for v, want := range map[string]time.Duration{"": defaultSilence, "0": 0, "2.5": 2500 * time.Millisecond, "x": defaultSilence, "-1": defaultSilence} {
		if got := silenceFromEnv(func(string) string { return v }); got != want {
			t.Errorf("%q: %v, want %v", v, got, want)
		}
	}
}
