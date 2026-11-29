package main

import (
	"bufio"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"strings"
	"sync/atomic"
)

// Client is a JSON-RPC 2.0 client over Unix domain socket.
type Client struct {
	closer io.Closer
	reader *bufio.Reader
	writer *bufio.Writer
	nextID atomic.Int64
	// hint, when set, supplies context for a read failure (a remote relay's stderr).
	hint func() string
	// token is this terminal's BEAGLE_PROCESS_TOKEN, sent as callerToken on the requests where the
	// daemon has to know which terminal is asking (see callerTokenMethods). Empty outside a BeagleTerm
	// terminal, on a remote host's connection, and for a daemon other than the one that started this
	// terminal. A secret: never printed, never logged, never part of an error.
	token string
}

// ProcessTokenEnv is where a BeagleTerm terminal finds the secret that proves which terminal it is.
const ProcessTokenEnv = "BEAGLE_PROCESS_TOKEN"

// callerTokenMethods are the method prefixes whose daemon handlers derive the caller from its token:
// the mailbox and sender (msg.*), a surface's owner (surface.*), what a terminal may type into, end or
// split (process.*, pane.*, operation.*). The daemon ignores a claimed as/from/caller that the token
// does not back, so an old beaglectl that sends none acts as no terminal.
var callerTokenMethods = []string{"msg.", "surface.", "process.", "pane.", "operation."}

func wantsCallerToken(method string) bool {
	for _, p := range callerTokenMethods {
		if strings.HasPrefix(method, p) {
			return true
		}
	}
	return false
}

// withCallerToken returns params with callerToken added, when params is (or marshals to) a JSON
// object. Anything else is returned unchanged.
func withCallerToken(params any, token string) any {
	if params == nil {
		return map[string]any{"callerToken": token}
	}
	raw, err := json.Marshal(params)
	if err != nil {
		return params
	}
	var obj map[string]json.RawMessage
	if json.Unmarshal(raw, &obj) != nil || obj == nil {
		return params
	}
	tok, _ := json.Marshal(token)
	obj["callerToken"] = tok
	return obj
}

// Connect establishes a connection to the Unix domain socket.
func Connect(socketPath string) (*Client, error) {
	conn, err := net.Dial("unix", socketPath)
	if err != nil {
		return nil, fmt.Errorf("connect to %s: %w", socketPath, err)
	}
	return &Client{
		closer: conn,
		reader: bufio.NewReader(conn),
		writer: bufio.NewWriter(conn),
	}, nil
}

// Close closes the connection.
func (c *Client) Close() error {
	return c.closer.Close()
}

// Call sends a JSON-RPC 2.0 request and waits for the response.
func (c *Client) Call(method string, params any) (json.RawMessage, error) {
	id := c.nextID.Add(1)

	req := map[string]any{
		"jsonrpc": "2.0",
		"id":      id,
		"method":  method,
	}
	if c.token != "" && wantsCallerToken(method) {
		params = withCallerToken(params, c.token)
	}
	if params != nil {
		req["params"] = params
	}

	data, err := json.Marshal(req)
	if err != nil {
		return nil, fmt.Errorf("marshal request: %w", err)
	}

	_, err = c.writer.Write(data)
	if err != nil {
		return nil, fmt.Errorf("write request: %w", err)
	}
	_, err = c.writer.WriteString("\n")
	if err != nil {
		return nil, fmt.Errorf("write newline: %w", err)
	}
	if err := c.writer.Flush(); err != nil {
		return nil, fmt.Errorf("flush: %w", err)
	}

	// Read until the response to THIS request. The daemon heartbeats "$/progress" notifications for
	// every in-flight request (that is what keeps a long operation.wait alive), and server-pushed
	// notifications can arrive between a request and its answer; neither carries our id.
	for {
		line, err := c.reader.ReadBytes('\n')
		if err != nil {
			if c.hint != nil {
				if h := c.hint(); h != "" {
					return nil, fmt.Errorf("read response: %w (%s)", err, h)
				}
			}
			return nil, fmt.Errorf("read response: %w", err)
		}

		var resp struct {
			ID     any              `json:"id"`
			Method string           `json:"method"`
			Result json.RawMessage  `json:"result"`
			Error  *json.RawMessage `json:"error"`
		}
		if err := json.Unmarshal(line, &resp); err != nil {
			// Not JSON: a login banner or MOTD ahead of the relay's first frame. Skip it.
			continue
		}
		if resp.Method != "" || resp.ID == nil {
			continue
		}
		if got, ok := resp.ID.(float64); !ok || int64(got) != id {
			continue
		}

		if resp.Error != nil {
			var rpcErr struct {
				Code    int             `json:"code"`
				Message string          `json:"message"`
				Data    json.RawMessage `json:"data"`
			}
			if err := json.Unmarshal(*resp.Error, &rpcErr); err == nil {
				return nil, &RPCError{Code: rpcErr.Code, Message: rpcErr.Message, Data: rpcErr.Data}
			}
			return nil, fmt.Errorf("rpc error: %s", string(*resp.Error))
		}

		return resp.Result, nil
	}
}

// RPCError is a JSON-RPC error reply. Data carries the daemon's machine-readable detail, e.g.
// {"reason":"not-found"}, so a caller can tell "no such operation" from "not finished".
type RPCError struct {
	Code    int
	Message string
	Data    json.RawMessage
}

func (e *RPCError) Error() string { return fmt.Sprintf("rpc error %d: %s", e.Code, e.Message) }

// Reason returns data.reason, or "" when the error carries none.
func (e *RPCError) Reason() string {
	var d struct {
		Reason string `json:"reason"`
	}
	_ = json.Unmarshal(e.Data, &d)
	return d.Reason
}

// Authenticate sends the auth request with the given key.
func (c *Client) Authenticate(key string) error {
	result, err := c.Call("auth", map[string]string{"key": key})
	if err != nil {
		return fmt.Errorf("auth failed: %w", err)
	}
	var authResult struct {
		Authenticated bool `json:"authenticated"`
	}
	if err := json.Unmarshal(result, &authResult); err != nil {
		return fmt.Errorf("parse auth result: %w", err)
	}
	if !authResult.Authenticated {
		return fmt.Errorf("authentication rejected")
	}
	return nil
}
