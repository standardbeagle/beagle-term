package main

import (
	"bufio"
	"errors"
	"io"
	"net"
	"strings"
	"testing"
	"time"
)

// pqPipe answers every request line with reply, over an in-memory connection.
func pqPipe(t *testing.T, reply string) func(string) (io.ReadWriteCloser, error) {
	t.Helper()
	return func(string) (io.ReadWriteCloser, error) {
		client, server := net.Pipe()
		go func() {
			defer server.Close()
			r := bufio.NewReader(server)
			for {
				if _, err := r.ReadString('\n'); err != nil {
					return
				}
				if _, err := io.WriteString(server, reply+"\n"); err != nil {
					return
				}
			}
		}()
		return client, nil
	}
}

func pqTestEnv(k string) string {
	switch k {
	case pqSocketEnv:
		return "/test/pq.sock"
	case pqTokenEnv:
		return "tok"
	}
	return ""
}

// A reply line that is not JSON is an error at once. It used to be skipped as if it were another request's
// reply, and the caller then waited for a reply that never came.
func TestPQ_AMalformedReply_IsAnError_NotAWait(t *testing.T) {
	old := pqDialer
	pqDialer = pqPipe(t, "this is not json")
	defer func() { pqDialer = old }()

	c, err := pqConnect(pqTestEnv)
	if err != nil {
		t.Fatal(err)
	}
	defer c.Close()
	done := make(chan error, 1)
	go func() { _, err := c.call("hello", nil); done <- err }()
	select {
	case err := <-done:
		if err == nil || !strings.Contains(err.Error(), "malformed reply") {
			t.Fatalf("err = %v, want a malformed reply error", err)
		}
	case <-time.After(5 * time.Second):
		t.Fatal("call is still waiting after a malformed reply")
	}
}

// A terminal that names an endpoint which cannot be reached falls back to a notice, and says why.
func TestPQ_AFallbackFromANamedEndpoint_SaysWhy(t *testing.T) {
	old, oldLog := pqDialer, pqFallbackLog
	pqDialer = func(string) (io.ReadWriteCloser, error) { return nil, errors.New("connection refused") }
	var said []string
	pqFallbackLog = func(s string) { said = append(said, s) }
	defer func() { pqDialer, pqFallbackLog = old, oldLog }()

	_, _, handled, err := pqAskNotice(noticePost{Title: "t"}, pqTestEnv)
	if handled || err != nil {
		t.Fatalf("handled=%v err=%v, want a fallback", handled, err)
	}
	if len(said) != 1 || !strings.Contains(said[0], "connection refused") {
		t.Fatalf("fallback said %q, want the reason", said)
	}

	// No endpoint at all is not a fault (a terminal that is not BeagleTerm): nothing is said.
	said = nil
	if _, _, handled, _ := pqAskNotice(noticePost{Title: "t"}, func(string) string { return "" }); handled || len(said) != 0 {
		t.Fatalf("handled=%v said=%q, want a silent fallback", handled, said)
	}
}
