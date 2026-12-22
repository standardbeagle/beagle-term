package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"math"
	"net"
	"strings"
	"testing"
	"time"
)

// pipeClient is a Client over one end of an in-memory pipe; the test drives the other end as the daemon.
func framePipeClient(t *testing.T) (*Client, net.Conn) {
	t.Helper()
	a, b := net.Pipe()
	t.Cleanup(func() { a.Close(); b.Close() })
	return &Client{closer: a, reader: bufio.NewReader(a), writer: bufio.NewWriter(a), silence: time.Minute}, b
}

// callAsync runs c.Call and returns its error on a channel, so a test can fail on a hang instead of hanging.
func callAsync(c *Client, method string, params any) <-chan error {
	done := make(chan error, 1)
	go func() { _, err := c.Call(method, params); done <- err }()
	return done
}

func waitErr(t *testing.T, done <-chan error) error {
	t.Helper()
	select {
	case err := <-done:
		return err
	case <-time.After(10 * time.Second):
		t.Fatal("the call did not return: a bad reply was waited out instead of reported")
		return nil
	}
}

// A reply that is JSON-shaped but broken is the daemon's answer gone wrong, not a banner line: it is reported at once,
// never waited out until the silence deadline says "the daemon sent nothing".
func TestCall_AMalformedReplyIsReportedNotWaitedOut(t *testing.T) {
	c, daemon := framePipeClient(t)
	done := callAsync(c, "health", nil)
	r := bufio.NewReader(daemon)
	if _, err := r.ReadBytes('\n'); err != nil {
		t.Fatal(err)
	}
	daemon.Write([]byte(`{"jsonrpc":"2.0","id":1,"result":{"status":` + "\n"))

	err := waitErr(t, done)
	if err == nil || !strings.Contains(err.Error(), "malformed") {
		t.Fatalf("want a malformed-reply error, got %v", err)
	}
}

// A reply longer than the frame limit is refused with a specific error, not read until memory runs out.
func TestCall_AReplyOverTheFrameLimitIsRefused(t *testing.T) {
	prev := maxReplyBytes
	maxReplyBytes = 1024
	t.Cleanup(func() { maxReplyBytes = prev })
	c, daemon := framePipeClient(t)
	done := callAsync(c, "health", nil)
	r := bufio.NewReader(daemon)
	if _, err := r.ReadBytes('\n'); err != nil {
		t.Fatal(err)
	}
	go daemon.Write([]byte(`{"jsonrpc":"2.0","id":1,"result":"` + strings.Repeat("x", 4096)))

	err := waitErr(t, done)
	if err == nil || !strings.Contains(err.Error(), "too large") {
		t.Fatalf("want a too-large error, got %v", err)
	}
}

// A request longer than the daemon reads is refused before anything is written: the daemon would drop the connection.
func TestCall_ARequestOverTheFrameLimitIsNotSent(t *testing.T) {
	prev := maxRequestChars
	maxRequestChars = 1024
	t.Cleanup(func() { maxRequestChars = prev })
	c, daemon := framePipeClient(t)
	wrote := make(chan int, 1)
	go func() {
		buf := make([]byte, 8192)
		n, _ := daemon.Read(buf)
		wrote <- n
	}()

	err := waitErr(t, callAsync(c, "file.write", map[string]string{"content": strings.Repeat("x", 4096)}))
	if err == nil || !strings.Contains(err.Error(), "too large") {
		t.Fatalf("want a too-large error, got %v", err)
	}
	select {
	case n := <-wrote:
		t.Fatalf("%d bytes of an oversized request reached the daemon", n)
	case <-time.After(100 * time.Millisecond):
	}
}

// An MCP result that cannot be encoded is answered with an error for its id; the agent is never left waiting.
func TestMCP_AnUnencodableResultIsAnsweredWithAnError(t *testing.T) {
	var out bytes.Buffer
	s := newMCPServer(nil, &out)
	s.writeResult(json.RawMessage(`7`), map[string]any{"value": math.NaN()})

	var reply struct {
		ID    int `json:"id"`
		Error *struct {
			Message string `json:"message"`
		} `json:"error"`
	}
	if err := json.Unmarshal(bytes.TrimSpace(out.Bytes()), &reply); err != nil {
		t.Fatalf("no reply was written (%q): %v", out.String(), err)
	}
	if reply.ID != 7 || reply.Error == nil {
		t.Fatalf("want an error for id 7, got %q", out.String())
	}
}

// An MCP request line longer than the limit is answered with an error, not read until memory runs out.
func TestMCP_ARequestOverTheLimitIsRefused(t *testing.T) {
	prev := maxReplyBytes
	maxReplyBytes = 1024
	t.Cleanup(func() { maxReplyBytes = prev })
	var out bytes.Buffer
	s := newMCPServer(nil, &out)
	s.serve(strings.NewReader(`{"jsonrpc":"2.0","id":3,"method":"tools/list","params":{"pad":"` + strings.Repeat("x", 4096) + "\"}}\n"))

	if !strings.Contains(out.String(), "too large") {
		t.Fatalf("want a too-large error, got %q", out.String())
	}
}
