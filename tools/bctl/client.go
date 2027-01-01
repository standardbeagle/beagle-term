package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

// Client is a JSON-RPC 2.0 client over Unix domain socket.
type Client struct {
	// connMu guards closer against Abandon, which another goroutine calls while Call dials again.
	connMu    sync.Mutex
	abandoned bool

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
	// silence is how long Call waits for ANY line from the daemon before giving up (0: forever).
	silence time.Duration
	// notes holds server-pushed notifications Call read past while waiting for its reply (an
	// events.subscribe's catch-up can arrive before the reply itself), for NextNotification. Bounded.
	notes []Notification
	// redial reaches this host's daemon again the way this client was connected, for a request that a daemon
	// which is being upgraded did not do (see Call). Nil: such a refusal is the caller's.
	redial func() (*Client, error)
}

// Notification is one server-pushed JSON-RPC notification.
type Notification struct {
	Method string
	Params json.RawMessage
}

// maxHeldNotes bounds what Call keeps for NextNotification; past it the oldest are lost, which a
// reader of events sees as a gap in the ids (and the daemon's own queue is smaller than this).
const maxHeldNotes = 4096

// ErrWaitTimeout is NextNotification's "nothing arrived in time". The connection is closed by then.
var ErrWaitTimeout = errors.New("timed out waiting")

// SilenceEnv overrides the read deadline in seconds; 0 turns it off.
const SilenceEnv = "BEAGLE_RPC_SILENCE_SECONDS"

// defaultSilence bounds a daemon or relay that has stopped answering. Deadlines are on silence, not
// duration: the daemon heartbeats $/progress for every in-flight request (first after 1s, then every
// 2s), so a long operation.wait or msg.recv --wait keeps resetting it, and only a dead daemon, a hung
// relay or a wedged SSH session runs it out. Before this a lost reply hung bctl - and an agent
// calling it - forever.
const defaultSilence = 60 * time.Second

func silenceFromEnv(getenv func(string) string) time.Duration {
	if v := strings.TrimSpace(getenv(SilenceEnv)); v != "" {
		if n, err := strconv.ParseFloat(v, 64); err == nil && n >= 0 {
			return time.Duration(n * float64(time.Second))
		}
	}
	return defaultSilence
}

// ProcessTokenEnv is where a BeagleTerm terminal finds the secret that proves which terminal it is.
const ProcessTokenEnv = "BEAGLE_PROCESS_TOKEN"

// callerTokenMethods are the method prefixes whose daemon handlers derive the caller from its token:
// the mailbox and sender (msg.*), a surface's owner (surface.*), what a terminal may type into, end or
// split (process.*, pane.*, operation.*), and which terminal a window command comes from (window.*:
// the window opens what it asks for beside it), whose terminal a custom event is about (events.emit), and
// which terminal holds a fleet lease (fleet.*), whose terminal a check report is about (check.*), and
// which terminal an HTTP request panel opens beside
// (http.request — only that method of http.*), and who posted a notice (notice.*: the poster's
// project, and that only the poster withdraws or waits on it), and the vault (secret.*: what the daemon
// answers a terminal, and which of its changes the user is asked about).
// The daemon ignores a claimed as/from/caller that the token
// does not back, so an old bctl that sends none acts as no terminal.
var callerTokenMethods = []string{"msg.", "surface.", "process.", "pane.", "operation.", "window.", "events.", "fleet.", "http.request", "check.", "secret."}

// git.history.propose and .requestapply say which terminal a proposed rebase comes from, where the user is asked; notice.* proves its poster the same way (notice_cli.go); browser.watch passes its caller to the window
// as window.call does (browser_watch.go).
func init() {
	callerTokenMethods = append(callerTokenMethods, "notice.", "browser.", "git.history.propose", "git.history.requestapply", "git.history.requesttest")
}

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
	conn, err := checkedDial(socketPath)
	if err != nil {
		return nil, fmt.Errorf("connect to %s: %w", socketPath, err)
	}
	return &Client{
		closer:  conn,
		reader:  bufio.NewReader(conn),
		writer:  bufio.NewWriter(conn),
		silence: silenceFromEnv(os.Getenv),
	}, nil
}

// Close closes the connection.
func (c *Client) Close() error {
	return c.closer.Close()
}

var errAbandoned = errors.New("the call was given up")

// Abandon ends a Call that runs on another goroutine: its connection closes, and it does not ask again on a new one.
func (c *Client) Abandon() {
	c.connMu.Lock()
	defer c.connMu.Unlock()
	c.abandoned = true
	_ = c.closer.Close()
}

// moveTo takes over the connection of next, unless the call was abandoned meanwhile.
func (c *Client) moveTo(next *Client) bool {
	c.connMu.Lock()
	defer c.connMu.Unlock()
	if c.abandoned {
		_ = next.Close()
		return false
	}
	_ = c.closer.Close()
	c.closer, c.reader, c.writer, c.hint, c.token = next.closer, next.reader, next.writer, next.hint, next.token
	return true
}

// upgradeWindow is how long Call keeps asking while the daemon is replaced by a newer one.
const upgradeWindow = 30 * time.Second

// Call sends a JSON-RPC 2.0 request and waits for the response. A daemon that is handing over to a newer one
// refuses what only the newer one can do, having done nothing: Call asks that one, so nobody sees the upgrade.
// One with no place for another program has done nothing either: Call asks again for a moment (server_full.go).
func (c *Client) Call(method string, params any) (json.RawMessage, error) {
	res, err := c.callOnce(method, params)
	if c.redial == nil || !notDone(err) {
		return res, err
	}
	start, asked := time.Now(), params
	// Which of the two it is can change on the way: the newer server can be full.
	window := func() time.Duration {
		if serverFull(err) {
			return serverFullWindow
		}
		return upgradeWindow
	}
	for pause := 100 * time.Millisecond; notDone(err) && time.Since(start) < window(); pause = min(2*pause, 2*time.Second) {
		if serverFull(err) {
			less, inTime := withLessWait(params, time.Since(start)+pause)
			if !inTime {
				break
			}
			asked = less
		}
		time.Sleep(pause)
		next, dialErr := c.redial()
		if dialErr != nil {
			continue // its socket is bound again in a moment
		}
		if !c.moveTo(next) {
			return nil, errAbandoned
		}
		res, err = c.callOnce(method, asked)
	}
	return res, err
}

// notDone is a refusal by a daemon that did nothing, where asking again can work.
func notDone(err error) bool { return notDoneForUpgrade(err) || serverFull(err) }

// notDoneForUpgrade is a refusal by a daemon that is handing over: nothing was done, and the newer daemon can do it.
func notDoneForUpgrade(err error) bool {
	var refused *RPCError
	if !errors.As(err, &refused) {
		return false
	}
	var d struct {
		Reason    string `json:"reason"`
		Upgrading bool   `json:"upgrading"`
	}
	_ = json.Unmarshal(refused.Data, &d)
	return d.Upgrading || d.Reason == "upgrading"
}

func (c *Client) callOnce(method string, params any) (json.RawMessage, error) {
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
	if err := requestTooLarge(method, data); err != nil {
		return nil, err
	}

	_, err = c.writer.Write(data)
	if err != nil {
		return nil, c.refusalBeforeWrite(fmt.Errorf("write request: %w", err))
	}
	_, err = c.writer.WriteString("\n")
	if err != nil {
		return nil, c.refusalBeforeWrite(fmt.Errorf("write newline: %w", err))
	}
	if err := c.writer.Flush(); err != nil {
		return nil, c.refusalBeforeWrite(fmt.Errorf("flush: %w", err))
	}

	// Read until the response to THIS request. The daemon heartbeats "$/progress" notifications for
	// every in-flight request (that is what keeps a long operation.wait alive), and server-pushed
	// notifications can arrive between a request and its answer; neither carries our id.
	for {
		line, err := c.readLine()
		if err != nil {
			if errors.Is(err, errSilent) {
				return nil, fmt.Errorf("no answer to %s: the daemon sent nothing for %s (it heartbeats every 2s while working; %s=0 waits forever)",
					method, c.silence, SilenceEnv)
			}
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
			// Not JSON: a login banner or MOTD ahead of the relay's first frame. Skip it. A line that starts as a frame
			// and does not parse is the daemon's answer gone wrong: waiting on would only end in "the daemon sent
			// nothing", which is false, so it is said now (its length, never its content: it may carry a secret).
			if t := bytes.TrimSpace(line); len(t) > 0 && t[0] == '{' {
				return nil, fmt.Errorf("malformed reply to %s from the session server (%d bytes): %v", method, len(line), err)
			}
			continue
		}
		if resp.Method == clientLimitNotice {
			return nil, clientLimitError(line)
		}
		if resp.Method == consentWaitingNotice {
			fmt.Fprintln(consentWaitingOut, consentWaitingText(line))
			continue
		}
		if resp.Method != "" || resp.ID == nil {
			c.hold(line, resp.Method)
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

// consentWaitingNotice is the daemon's word that the request waits for the user's Allow or Deny. Without it a command
// that takes minutes looks hung.
const consentWaitingNotice = "consent.waiting"

// consentWaitingOut is stderr: a command's output stays what it asked for.
var consentWaitingOut io.Writer = os.Stderr

func consentWaitingText(line []byte) string {
	var n struct {
		Params struct {
			Seconds int `json:"seconds"`
		} `json:"params"`
	}
	_ = json.Unmarshal(line, &n)
	const text = "Waiting for the user to answer in the BeagleTerm window"
	switch s := n.Params.Seconds; {
	case s <= 0:
		return text + "."
	case s%60 == 0 && s > 60:
		return fmt.Sprintf("%s, for up to %d minutes.", text, s/60)
	default:
		return fmt.Sprintf("%s, for up to %d seconds.", text, s)
	}
}

func (c *Client) hold(line []byte, method string) {
	if method == "" || method == "$/progress" {
		return
	}
	var n struct {
		Params json.RawMessage `json:"params"`
	}
	_ = json.Unmarshal(line, &n)
	if len(c.notes) >= maxHeldNotes {
		c.notes = c.notes[1:]
	}
	c.notes = append(c.notes, Notification{Method: method, Params: n.Params})
}

// NextNotification returns the next server-pushed notification (other than $/progress), first from
// those Call held, then from the wire, waiting at most timeout (<= 0: until the connection ends).
// ErrWaitTimeout leaves the connection closed: a watcher that times out is done with it.
func (c *Client) NextNotification(timeout time.Duration) (Notification, error) {
	if len(c.notes) > 0 {
		n := c.notes[0]
		c.notes = c.notes[1:]
		return n, nil
	}
	var expired atomic.Bool
	var t *time.Timer
	if timeout > 0 {
		t = time.AfterFunc(timeout, func() {
			expired.Store(true)
			_ = c.closer.Close()
		})
		defer t.Stop()
	}
	for {
		line, err := readBoundedLine(c.reader)
		if err != nil {
			if expired.Load() {
				return Notification{}, ErrWaitTimeout
			}
			return Notification{}, err
		}
		var n struct {
			Method string          `json:"method"`
			Params json.RawMessage `json:"params"`
		}
		if json.Unmarshal(line, &n) != nil || n.Method == "" || n.Method == "$/progress" {
			continue
		}
		return Notification{Method: n.Method, Params: n.Params}, nil
	}
}

var errSilent = errors.New("daemon silent")

// readLine reads one line, giving up after c.silence with no byte from the daemon. A timer closes the
// connection rather than setting a read deadline, because a relay's stdout pipe has no deadline on
// every platform; a connection that went silent mid-request cannot be reused anyway.
func (c *Client) readLine() ([]byte, error) {
	if c.silence <= 0 {
		return c.tooLargeCloses(readBoundedLine(c.reader))
	}
	var expired atomic.Bool
	t := time.AfterFunc(c.silence, func() {
		expired.Store(true)
		_ = c.closer.Close()
	})
	line, err := c.tooLargeCloses(readBoundedLine(c.reader))
	t.Stop()
	if err != nil && expired.Load() {
		return nil, errSilent
	}
	return line, err
}

// tooLargeCloses closes the connection after an oversized line: the rest of that frame is still on the wire, and
// nothing read after it would be a frame.
func (c *Client) tooLargeCloses(line []byte, err error) ([]byte, error) {
	if errors.Is(err, errFrameTooLarge) {
		_ = c.closer.Close()
		return nil, fmt.Errorf("reply from the session server is too large: %w", err)
	}
	return line, err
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
