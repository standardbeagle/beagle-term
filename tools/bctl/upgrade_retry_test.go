package main

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"testing"
)

// answering is a client whose daemon answers every request with one reply (a "result" or "error" member).
func answering(t *testing.T, reply string, asked *[]string) *Client {
	t.Helper()
	near, far := net.Pipe()
	t.Cleanup(func() { near.Close(); far.Close() })
	go func() {
		r := bufio.NewReader(far)
		for {
			line, err := r.ReadBytes('\n')
			if err != nil {
				return
			}
			var req struct {
				ID     int64  `json:"id"`
				Method string `json:"method"`
			}
			_ = json.Unmarshal(line, &req)
			*asked = append(*asked, req.Method)
			if _, err := io.WriteString(far, fmt.Sprintf(`{"jsonrpc":"2.0","id":%d,%s}`+"\n", req.ID, reply)); err != nil {
				return
			}
		}
	}()
	return &Client{closer: near, reader: bufio.NewReader(near), writer: bufio.NewWriter(near)}
}

func TestCallAsksTheNewDaemonWhenTheOldOneDidNothing(t *testing.T) {
	for name, refusal := range map[string]string{
		"asked again": `"error":{"code":-32602,"message":"handing over","data":{"reason":"upgrading"}}`,
		"new work":    `"error":{"code":-32050,"message":"handing over","data":{"reason":"draining","upgrading":true}}`,
	} {
		t.Run(name, func(t *testing.T) {
			var old, next []string
			c := answering(t, refusal, &old)
			dials := 0
			c.redial = func() (*Client, error) {
				if dials++; dials == 1 {
					return nil, errors.New("not bound yet")
				}
				n := answering(t, `"result":{"done":true}`, &next)
				n.token = "new"
				return n, nil
			}
			res, err := c.Call("msg.recv", map[string]any{})
			if err != nil || string(res) != `{"done":true}` {
				t.Fatalf("got %s, %v", res, err)
			}
			if len(old) != 1 || len(next) != 1 || dials != 2 || c.token != "new" {
				t.Fatalf("old %v, new %v, dials %d", old, next, dials)
			}
			// The client stays on the new daemon.
			if _, err := c.Call("health", nil); err != nil || len(next) != 2 {
				t.Fatalf("after it: %v, %v", next, err)
			}
		})
	}
}

func TestCallLeavesOtherRefusalsAlone(t *testing.T) {
	var asked []string
	c := answering(t, `"error":{"code":-32050,"message":"draining","data":{"reason":"draining","planId":"p"}}`, &asked)
	c.redial = func() (*Client, error) { t.Fatal("redialled"); return nil, nil }
	var refused *RPCError
	if _, err := c.Call("process.spawn", nil); !errors.As(err, &refused) || refused.Reason() != "draining" || len(asked) != 1 {
		t.Fatalf("got %v after %v", err, asked)
	}
}

// Given up while it was asking again: the newer daemon must not get a request nobody waits for.
func TestAnAbandonedCallDoesNotAskAgain(t *testing.T) {
	var old, next []string
	c := answering(t, `"error":{"code":-32602,"message":"handing over","data":{"reason":"upgrading"}}`, &old)
	c.redial = func() (*Client, error) {
		done := make(chan struct{})
		go func() { c.Abandon(); close(done) }()
		<-done
		return answering(t, `"result":{"done":true}`, &next), nil
	}
	if _, err := c.Call("git.history.requestapply", map[string]any{}); !errors.Is(err, errAbandoned) || len(next) != 0 {
		t.Fatalf("got %v; the newer daemon was asked %v", err, next)
	}
}
