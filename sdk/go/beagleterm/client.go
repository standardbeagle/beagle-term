package beagleterm

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"os"
	"sync"
	"sync/atomic"
)

// Environment variable names used by the protocol.
const (
	EnvSocket = "BEAGLE_TERMINAL_SOCKET"
	EnvAuth   = "BEAGLE_TERMINAL_AUTH"
)

// Client is a thread-safe JSON-RPC 2.0 client for the BeagleTerm Terminal Socket Protocol.
// It connects to the terminal host over a Unix domain socket and auto-authenticates.
// Multiple goroutines may call methods on a Client concurrently.
type Client struct {
	conn   net.Conn
	writer *bufio.Writer

	// nextID is atomically incremented to produce unique request IDs.
	nextID atomic.Int64

	// pending tracks in-flight requests by their ID.
	// Each entry is a channel that will receive exactly one *Response.
	pending   map[int64]chan *Response
	pendingMu sync.Mutex

	// notificationHandlers maps notification method names to handler functions.
	notificationHandlers   map[string]func(json.RawMessage)
	notificationHandlersMu sync.RWMutex

	// writeMu serializes writes to the underlying connection.
	writeMu sync.Mutex

	// eventTopicHandlers maps event topics to per-topic handlers for event.delivery.
	eventTopicHandlers        map[string]func(json.RawMessage)
	eventHandlersMu           sync.RWMutex
	installEventDispatcherOnce sync.Once

	// done is closed when the read loop exits.
	done chan struct{}

	// closeOnce ensures Close is called at most once.
	closeOnce sync.Once

	// readErr stores the first error from the read loop.
	readErr atomic.Pointer[error]
}

// NewClient creates a new Client by reading BEAGLE_TERMINAL_SOCKET and BEAGLE_TERMINAL_AUTH
// from environment variables, connecting to the Unix domain socket, and authenticating.
// The provided context controls the connect and auth timeout.
func NewClient(ctx context.Context) (*Client, error) {
	socketPath := os.Getenv(EnvSocket)
	if socketPath == "" {
		return nil, fmt.Errorf("beagleterm: environment variable %s is not set", EnvSocket)
	}

	authKey := os.Getenv(EnvAuth)
	if authKey == "" {
		return nil, fmt.Errorf("beagleterm: environment variable %s is not set", EnvAuth)
	}

	return NewClientWithConfig(ctx, socketPath, authKey)
}

// NewClientWithConfig creates a new Client with explicit socket path and auth key,
// connects to the Unix domain socket, and authenticates.
// The provided context controls the connect and auth timeout.
func NewClientWithConfig(ctx context.Context, socketPath, authKey string) (*Client, error) {
	if socketPath == "" {
		return nil, errors.New("beagleterm: socket path must not be empty")
	}
	if authKey == "" {
		return nil, errors.New("beagleterm: auth key must not be empty")
	}

	var d net.Dialer
	conn, err := d.DialContext(ctx, "unix", socketPath)
	if err != nil {
		return nil, fmt.Errorf("beagleterm: connecting to %s: %w", socketPath, err)
	}

	c := &Client{
		conn:                 conn,
		writer:               bufio.NewWriter(conn),
		pending:              make(map[int64]chan *Response),
		notificationHandlers: make(map[string]func(json.RawMessage)),
		eventTopicHandlers:   make(map[string]func(json.RawMessage)),
		done:                 make(chan struct{}),
	}

	// Start the read loop before authenticating so we can receive the auth response.
	go c.readLoop()

	// Authenticate.
	if err := c.authenticate(ctx, authKey); err != nil {
		c.Close() //nolint:errcheck
		return nil, err
	}

	return c, nil
}

// Close shuts down the client, closing the connection and waiting for the read loop to finish.
// It is safe to call Close multiple times; subsequent calls are no-ops.
func (c *Client) Close() error {
	var closeErr error
	c.closeOnce.Do(func() {
		closeErr = c.conn.Close()
		<-c.done

		// Fail all pending requests.
		c.pendingMu.Lock()
		for id, ch := range c.pending {
			ch <- &Response{
				Error: &RPCError{Code: ErrInternalError, Message: "client closed"},
			}
			delete(c.pending, id)
		}
		c.pendingMu.Unlock()
	})
	return closeErr
}

// authenticate sends the auth request and checks the response.
func (c *Client) authenticate(ctx context.Context, key string) error {
	type authParams struct {
		Key string `json:"key"`
	}
	type authResult struct {
		Authenticated bool `json:"authenticated"`
	}

	raw, err := c.call(ctx, "auth", &authParams{Key: key})
	if err != nil {
		return fmt.Errorf("beagleterm: authentication failed: %w", err)
	}

	var result authResult
	if err := json.Unmarshal(raw, &result); err != nil {
		return fmt.Errorf("beagleterm: parsing auth result: %w", err)
	}

	if !result.Authenticated {
		return errors.New("beagleterm: server did not confirm authentication")
	}
	return nil
}

// call sends a JSON-RPC request and waits for the corresponding response.
// It returns the raw result JSON on success, or an error (including *RPCError) on failure.
func (c *Client) call(ctx context.Context, method string, params any) (json.RawMessage, error) {
	id := c.nextID.Add(1)

	data, err := marshalRequest(method, params, id)
	if err != nil {
		return nil, err
	}

	// Register the pending channel before writing so we never miss the response.
	ch := make(chan *Response, 1)
	c.pendingMu.Lock()
	c.pending[id] = ch
	c.pendingMu.Unlock()

	// Write the request line.
	if err := c.writeLine(data); err != nil {
		c.pendingMu.Lock()
		delete(c.pending, id)
		c.pendingMu.Unlock()
		return nil, fmt.Errorf("beagleterm: writing request for %q: %w", method, err)
	}

	// Wait for the response or context cancellation.
	select {
	case resp := <-ch:
		if resp.Error != nil {
			return nil, resp.Error
		}
		return resp.Result, nil
	case <-ctx.Done():
		c.pendingMu.Lock()
		delete(c.pending, id)
		c.pendingMu.Unlock()
		return nil, fmt.Errorf("beagleterm: request %q cancelled: %w", method, ctx.Err())
	case <-c.done:
		// Read loop exited; check for stored error.
		if errp := c.readErr.Load(); errp != nil {
			return nil, fmt.Errorf("beagleterm: connection lost during %q: %w", method, *errp)
		}
		return nil, fmt.Errorf("beagleterm: connection closed during %q", method)
	}
}

// writeLine appends a newline to data and writes it to the connection atomically.
func (c *Client) writeLine(data []byte) error {
	c.writeMu.Lock()
	defer c.writeMu.Unlock()

	if _, err := c.writer.Write(data); err != nil {
		return err
	}
	if err := c.writer.WriteByte('\n'); err != nil {
		return err
	}
	return c.writer.Flush()
}

// readLoop continuously reads newline-delimited JSON messages from the connection.
// It dispatches responses to pending callers and notifications to registered handlers.
func (c *Client) readLoop() {
	defer close(c.done)

	scanner := bufio.NewScanner(c.conn)
	// Allow up to 1 MB per line (generous for large srcdoc payloads etc.).
	scanner.Buffer(make([]byte, 0, 64*1024), 1024*1024)

	for scanner.Scan() {
		line := scanner.Bytes()
		if len(line) == 0 {
			continue
		}

		var msg rawMessage
		if err := json.Unmarshal(line, &msg); err != nil {
			// Malformed JSON; skip it.
			continue
		}

		if msg.isResponse() {
			c.pendingMu.Lock()
			ch, ok := c.pending[*msg.ID]
			if ok {
				delete(c.pending, *msg.ID)
			}
			c.pendingMu.Unlock()

			if ok {
				ch <- &Response{
					Jsonrpc: msg.Jsonrpc,
					Result:  msg.Result,
					Error:   msg.Error,
					ID:      *msg.ID,
				}
			}
		} else if msg.isNotification() {
			c.notificationHandlersMu.RLock()
			handler, ok := c.notificationHandlers[msg.Method]
			c.notificationHandlersMu.RUnlock()

			if ok {
				// Run handler in a separate goroutine to avoid blocking the read loop.
				params := make(json.RawMessage, len(msg.Params))
				copy(params, msg.Params)
				go handler(params)
			}
		}
	}

	if err := scanner.Err(); err != nil {
		c.readErr.Store(&err)
	}
}

// onNotification registers a handler for a specific JSON-RPC notification method.
// If a handler was already registered for the method, it is replaced.
func (c *Client) onNotification(method string, handler func(json.RawMessage)) {
	c.notificationHandlersMu.Lock()
	defer c.notificationHandlersMu.Unlock()
	c.notificationHandlers[method] = handler
}

// removeNotification removes the notification handler for the given method.
func (c *Client) removeNotification(method string) {
	c.notificationHandlersMu.Lock()
	defer c.notificationHandlersMu.Unlock()
	delete(c.notificationHandlers, method)
}
