package main

// A client of the open Program Question and Program Open/Edit protocols (docs/protocols/program-question.md,
// docs/protocols/program-edit.md). Unlike every other bctl call it does not talk to the BeagleTerm daemon's
// own RPC: it speaks the protocol on the endpoint named in PROGRAM_QUESTION_SOCKET with the token in
// PROGRAM_QUESTION_TOKEN, so it works in ANY terminal that implements the protocol, and the same code is what
// BeagleTerm's daemon is tested against.

import (
	"bufio"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strings"
)

const (
	pqSocketEnv = "PROGRAM_QUESTION_SOCKET"
	pqTokenEnv  = "PROGRAM_QUESTION_TOKEN"
	pqAskEnv    = "PROGRAM_QUESTION_ASK"
	// pqMaxLine bounds one reply line, as the daemon bounds a request (the spec's 65536-byte minimum, with room
	// for an inline edit's content).
	pqMaxLine = 4 << 20
)

// pqError is a refusal from the endpoint: its JSON-RPC code, message and the spec's reason.
type pqError struct {
	Code       int
	Message    string
	Reason     string
	RetryAfter int
}

func (e *pqError) Error() string {
	if e.Reason != "" {
		return fmt.Sprintf("%s (%s)", e.Message, e.Reason)
	}
	return e.Message
}

// errPQUnavailable means the protocol cannot be used here: no variables, no connection, a token the terminal
// does not know, or a terminal that says it is unavailable. Callers fall back.
var errPQUnavailable = errors.New("the Program Question protocol is not available in this terminal")

// pqEnv reads the endpoint and token. ok is false unless both are set.
func pqEnv(getenv func(string) string) (endpoint, token string, ok bool) {
	endpoint, token = strings.TrimSpace(getenv(pqSocketEnv)), strings.TrimSpace(getenv(pqTokenEnv))
	return endpoint, token, endpoint != "" && token != ""
}

type pqClient struct {
	conn   io.ReadWriteCloser
	r      *bufio.Reader
	token  string
	nextID int
}

// pqFallbackLog reports why a named endpoint was not used (stderr: an MCP server's stdout is its protocol); a
// test replaces it.
var pqFallbackLog = func(s string) { fmt.Fprintln(os.Stderr, s) }

// pqDialer opens the endpoint; a test replaces it.
var pqDialer = func(endpoint string) (io.ReadWriteCloser, error) {
	// A Windows named pipe opens as a file; anything else is a Unix domain socket path.
	if strings.HasPrefix(endpoint, `\\.\pipe\`) {
		return os.OpenFile(endpoint, os.O_RDWR, 0)
	}
	return checkedDial(endpoint)
}

// pqConnect connects to the endpoint the environment names. errPQUnavailable when there is none or it refuses
// the connection.
func pqConnect(getenv func(string) string) (*pqClient, error) {
	endpoint, token, ok := pqEnv(getenv)
	if !ok {
		return nil, errPQUnavailable
	}
	conn, err := pqDialer(endpoint)
	if err != nil {
		return nil, fmt.Errorf("%w: %v", errPQUnavailable, err)
	}
	return &pqClient{conn: conn, r: bufio.NewReaderSize(conn, 64<<10), token: token}, nil
}

func (c *pqClient) Close() error { return c.conn.Close() }

// call sends one request with the token added and reads replies until its own. A refusal is a *pqError; a
// bad-token or unavailable refusal is ALSO reported as errPQUnavailable (errors.Is), so callers fall back.
func (c *pqClient) call(method string, params map[string]any) (json.RawMessage, error) {
	c.nextID++
	id := c.nextID
	p := map[string]any{}
	for k, v := range params {
		p[k] = v
	}
	p["token"] = c.token
	line, err := json.Marshal(map[string]any{"jsonrpc": "2.0", "id": id, "method": method, "params": p})
	if err != nil {
		return nil, err
	}
	if _, err := c.conn.Write(append(line, '\n')); err != nil {
		return nil, fmt.Errorf("send %s: %w", method, err)
	}
	for {
		raw, err := c.readLine()
		if err != nil {
			return nil, fmt.Errorf("read %s reply: %w", method, err)
		}
		var resp struct {
			ID     json.RawMessage `json:"id"`
			Result json.RawMessage `json:"result"`
			Error  *struct {
				Code    int    `json:"code"`
				Message string `json:"message"`
				Data    struct {
					Reason     string `json:"reason"`
					RetryAfter int    `json:"retryAfter"`
				} `json:"data"`
			} `json:"error"`
		}
		if json.Unmarshal(raw, &resp) != nil {
			// The terminal sends only responses, each one JSON: a line that is not is a broken reply, never one
			// to skip, or the caller waits for a reply that is not coming.
			return nil, fmt.Errorf("read %s reply: malformed reply (%d bytes)", method, len(raw))
		}
		if string(resp.ID) != fmt.Sprint(id) {
			continue // another request's reply (we send one at a time, so this is only defensive)
		}
		if resp.Error != nil {
			e := &pqError{Code: resp.Error.Code, Message: resp.Error.Message, Reason: resp.Error.Data.Reason, RetryAfter: resp.Error.Data.RetryAfter}
			if e.Reason == "bad-token" || e.Reason == "unavailable" || e.Code == -32601 {
				return nil, fmt.Errorf("%w: %v", errPQUnavailable, e)
			}
			return nil, e
		}
		return resp.Result, nil
	}
}

func (c *pqClient) readLine() ([]byte, error) {
	var buf []byte
	for {
		chunk, isPrefix, err := c.r.ReadLine()
		if err != nil {
			return nil, err
		}
		buf = append(buf, chunk...)
		if len(buf) > pqMaxLine {
			return nil, errors.New("reply too large")
		}
		if !isPrefix {
			return buf, nil
		}
	}
}

// pqHello is the shared hello's reply.
type pqHello struct {
	Terminal  string                     `json:"terminal"`
	Protocols map[string]json.RawMessage `json:"protocols"`
}

func (c *pqClient) hello() (*pqHello, error) {
	raw, err := c.call("hello", nil)
	if err != nil {
		return nil, err
	}
	var h pqHello
	if err := json.Unmarshal(raw, &h); err != nil {
		return nil, err
	}
	return &h, nil
}

// pqRound is a round's state (docs/protocols/program-question.md, Round state).
type pqRound struct {
	ID        string  `json:"id"`
	State     string  `json:"state"`
	Key       *string `json:"key"`
	Thread    *string `json:"thread"`
	CreatedAt string  `json:"createdAt"`
	ExpiresAt *string `json:"expiresAt"`
	ClosedAt  *string `json:"closedAt"`
	Reason    string  `json:"reason,omitempty"`
	// SnoozedUntil is when the user has put an open round off to.
	SnoozedUntil string `json:"snoozedUntil,omitempty"`
	Answer       *struct {
		Questions map[string]pqAnswer `json:"questions"`
		At        string              `json:"at"`
	} `json:"answer,omitempty"`
}

type pqAnswer struct {
	Choices []string `json:"choices"`
	Text    *string  `json:"text"`
}

func decodeRound(raw json.RawMessage) (*pqRound, error) {
	var r pqRound
	if err := json.Unmarshal(raw, &r); err != nil {
		return nil, err
	}
	return &r, nil
}
