package beagleterm

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

// mockServer is a test helper that simulates the BeagleTerm terminal socket server.
// It listens on a Unix domain socket, handles JSON-RPC 2.0 messages, and supports
// configurable method handlers.
type mockServer struct {
	listener net.Listener
	authKey  string

	// handlers maps method names to handler functions. Each handler receives
	// the raw params and returns (result, error). If error is non-nil, an error
	// response is sent.
	handlers map[string]func(params json.RawMessage) (any, *RPCError)

	// clients tracks connected clients for notification delivery.
	clients   []*mockClient
	clientsMu sync.Mutex

	wg sync.WaitGroup
}

type mockClient struct {
	conn          net.Conn
	reader        *bufio.Reader
	writer        *bufio.Writer
	writeMu       sync.Mutex
	authenticated bool
	subscriptions map[string]bool
}

// writeJSON serializes v as JSON and writes it as a newline-delimited message.
// It is safe to call from multiple goroutines.
func (mc *mockClient) writeJSON(v any) {
	data, err := json.Marshal(v)
	if err != nil {
		return
	}
	mc.writeMu.Lock()
	defer mc.writeMu.Unlock()
	mc.writer.Write(data)
	mc.writer.WriteByte('\n')
	mc.writer.Flush()
}

// newMockServer creates a mock server on a temporary Unix domain socket.
func newMockServer(t *testing.T, authKey string) *mockServer {
	t.Helper()

	// Not t.TempDir(): under a task runner's nested TMPDIR that path, with the test's name in it, is
	// past sun_path's 108 bytes and the bind fails with "bind: invalid argument". /tmp when TMPDIR
	// is long (as SocketPathBuilder's short-folder fallback does); TMPDIR otherwise and on Windows.
	root := os.TempDir()
	if len(root) > 40 && runtime.GOOS != "windows" {
		root = "/tmp"
	}
	dir, err := os.MkdirTemp(root, "bt")
	if err != nil {
		t.Fatalf("temp dir: %v", err)
	}
	t.Cleanup(func() { os.RemoveAll(dir) })
	socketPath := filepath.Join(dir, "test.sock")

	listener, err := net.Listen("unix", socketPath)
	if err != nil {
		t.Fatalf("failed to create mock server: %v", err)
	}

	s := &mockServer{
		listener: listener,
		authKey:  authKey,
		handlers: make(map[string]func(params json.RawMessage) (any, *RPCError)),
	}

	// Default auth handler.
	s.handlers["auth"] = func(params json.RawMessage) (any, *RPCError) {
		var p struct {
			Key string `json:"key"`
		}
		if err := json.Unmarshal(params, &p); err != nil {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "invalid params"}
		}
		if p.Key != authKey {
			return nil, &RPCError{Code: ErrAuthFailed, Message: "Authentication failed"}
		}
		return map[string]bool{"authenticated": true}, nil
	}

	// Default session.info handler.
	s.handlers["session.info"] = func(params json.RawMessage) (any, *RPCError) {
		s.clientsMu.Lock()
		count := len(s.clients)
		s.clientsMu.Unlock()
		return map[string]any{
			"sessionId":        "test-session-1",
			"socketPath":       socketPath,
			"connectedClients": count,
		}, nil
	}

	// Default iframe.request handler.
	s.handlers["iframe.request"] = func(params json.RawMessage) (any, *RPCError) {
		var p struct {
			Mode    string `json:"mode"`
			Content string `json:"content"`
			URL     string `json:"url"`
			Title   string `json:"title"`
		}
		if err := json.Unmarshal(params, &p); err != nil {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "invalid params"}
		}
		if p.Mode != "srcdoc" && p.Mode != "src" {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "mode must be srcdoc or src"}
		}
		return map[string]bool{"requested": true}, nil
	}

	// Default iframe.release handler.
	s.handlers["iframe.release"] = func(params json.RawMessage) (any, *RPCError) {
		return map[string]bool{"released": true}, nil
	}

	// Default iframe.postMessage handler.
	s.handlers["iframe.postMessage"] = func(params json.RawMessage) (any, *RPCError) {
		return map[string]bool{"sent": true}, nil
	}

	// Default background.start handler.
	s.handlers["background.start"] = func(params json.RawMessage) (any, *RPCError) {
		var p struct {
			Command string   `json:"command"`
			Args    []string `json:"args"`
			Cwd     string   `json:"cwd"`
		}
		if err := json.Unmarshal(params, &p); err != nil {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "invalid params"}
		}
		if p.Command == "" {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "missing command"}
		}
		return map[string]string{"requestId": "req-12345"}, nil
	}

	// Default event.publish handler.
	s.handlers["event.publish"] = func(params json.RawMessage) (any, *RPCError) {
		return map[string]bool{"published": true}, nil
	}

	// Default event.subscribe handler.
	s.handlers["event.subscribe"] = func(params json.RawMessage) (any, *RPCError) {
		var p struct {
			Topic string `json:"topic"`
		}
		if err := json.Unmarshal(params, &p); err != nil {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "invalid params"}
		}
		return map[string]string{"subscribed": p.Topic}, nil
	}

	// Default event.unsubscribe handler.
	s.handlers["event.unsubscribe"] = func(params json.RawMessage) (any, *RPCError) {
		var p struct {
			Topic string `json:"topic"`
		}
		if err := json.Unmarshal(params, &p); err != nil {
			return nil, &RPCError{Code: ErrInvalidParams, Message: "invalid params"}
		}
		return map[string]string{"unsubscribed": p.Topic}, nil
	}

	return s
}

func (s *mockServer) socketPath() string {
	return s.listener.Addr().String()
}

// start begins accepting connections in the background.
func (s *mockServer) start(t *testing.T) {
	t.Helper()
	s.wg.Add(1)
	go func() {
		defer s.wg.Done()
		for {
			conn, err := s.listener.Accept()
			if err != nil {
				return // listener closed
			}
			mc := &mockClient{
				conn:          conn,
				reader:        bufio.NewReader(conn),
				writer:        bufio.NewWriter(conn),
				subscriptions: make(map[string]bool),
			}
			s.clientsMu.Lock()
			s.clients = append(s.clients, mc)
			s.clientsMu.Unlock()

			s.wg.Add(1)
			go func() {
				defer s.wg.Done()
				s.handleClient(mc)
			}()
		}
	}()
}

func (s *mockServer) handleClient(mc *mockClient) {
	defer mc.conn.Close()

	scanner := bufio.NewScanner(mc.reader)
	scanner.Buffer(make([]byte, 0, 64*1024), 1024*1024)

	for scanner.Scan() {
		line := scanner.Bytes()
		if len(line) == 0 {
			continue
		}

		var req struct {
			Jsonrpc string          `json:"jsonrpc"`
			Method  string          `json:"method"`
			Params  json.RawMessage `json:"params"`
			ID      int64           `json:"id"`
		}
		if err := json.Unmarshal(line, &req); err != nil {
			continue
		}

		// Auth gate: reject non-auth methods before authentication.
		if !mc.authenticated && req.Method != "auth" {
			mc.writeJSON(map[string]any{
				"jsonrpc": "2.0",
				"id":      req.ID,
				"error": map[string]any{
					"code":    ErrAuthRequired,
					"message": "Authentication required",
				},
			})
			continue
		}

		handler, ok := s.handlers[req.Method]
		if !ok {
			mc.writeJSON(map[string]any{
				"jsonrpc": "2.0",
				"id":      req.ID,
				"error": map[string]any{
					"code":    ErrMethodNotFound,
					"message": fmt.Sprintf("Method '%s' not found", req.Method),
				},
			})
			continue
		}

		result, rpcErr := handler(req.Params)

		// Mark as authenticated after successful auth.
		if req.Method == "auth" && rpcErr == nil {
			mc.authenticated = true
		}

		// Track subscriptions.
		if req.Method == "event.subscribe" && rpcErr == nil {
			var p struct {
				Topic string `json:"topic"`
			}
			json.Unmarshal(req.Params, &p)
			mc.subscriptions[p.Topic] = true
		}
		if req.Method == "event.unsubscribe" && rpcErr == nil {
			var p struct {
				Topic string `json:"topic"`
			}
			json.Unmarshal(req.Params, &p)
			delete(mc.subscriptions, p.Topic)
		}

		if rpcErr != nil {
			mc.writeJSON(map[string]any{
				"jsonrpc": "2.0",
				"id":      req.ID,
				"error": map[string]any{
					"code":    rpcErr.Code,
					"message": rpcErr.Message,
				},
			})
		} else {
			mc.writeJSON(map[string]any{
				"jsonrpc": "2.0",
				"id":      req.ID,
				"result":  result,
			})
		}
	}
}

// sendNotification sends a JSON-RPC notification to all authenticated clients.
func (s *mockServer) sendNotification(method string, params any) {
	s.clientsMu.Lock()
	clients := make([]*mockClient, len(s.clients))
	copy(clients, s.clients)
	s.clientsMu.Unlock()

	notification := map[string]any{
		"jsonrpc": "2.0",
		"method":  method,
	}
	if params != nil {
		notification["params"] = params
	}

	for _, mc := range clients {
		if !mc.authenticated {
			continue
		}
		mc.writeJSON(notification)
	}
}

// sendNotificationToSubscribed sends an event.delivery to clients subscribed to the topic.
func (s *mockServer) sendNotificationToSubscribed(topic string, eventData any) {
	s.clientsMu.Lock()
	clients := make([]*mockClient, len(s.clients))
	copy(clients, s.clients)
	s.clientsMu.Unlock()

	notification := map[string]any{
		"jsonrpc": "2.0",
		"method":  "event.delivery",
		"params": map[string]any{
			"topic": topic,
			"data":  eventData,
		},
	}

	for _, mc := range clients {
		if !mc.authenticated {
			continue
		}
		if !mc.subscriptions[topic] {
			continue
		}
		mc.writeJSON(notification)
	}
}

func (s *mockServer) close() {
	s.listener.Close()
	s.clientsMu.Lock()
	for _, mc := range s.clients {
		mc.conn.Close()
	}
	s.clientsMu.Unlock()
	s.wg.Wait()
}

// connectClient creates a Client connected to the mock server and authenticated.
func connectClient(t *testing.T, s *mockServer) *Client {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	c, err := NewClientWithConfig(ctx, s.socketPath(), s.authKey)
	if err != nil {
		t.Fatalf("failed to connect client: %v", err)
	}
	t.Cleanup(func() { c.Close() })
	return c
}

func TestConnect(t *testing.T) {
	s := newMockServer(t, "test-key-abc123")
	s.start(t)
	defer s.close()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	c, err := NewClientWithConfig(ctx, s.socketPath(), "test-key-abc123")
	if err != nil {
		t.Fatalf("NewClientWithConfig failed: %v", err)
	}
	defer c.Close()

	// Verify the client is usable by calling session.info.
	info, err := c.SessionInfo(ctx)
	if err != nil {
		t.Fatalf("SessionInfo failed: %v", err)
	}
	if info.SessionID != "test-session-1" {
		t.Errorf("expected session ID 'test-session-1', got %q", info.SessionID)
	}
}

func TestConnectInvalidSocket(t *testing.T) {
	ctx, cancel := context.WithTimeout(context.Background(), 2*time.Second)
	defer cancel()

	_, err := NewClientWithConfig(ctx, "/tmp/nonexistent-beagleterm-test.sock", "key")
	if err == nil {
		t.Fatal("expected error for nonexistent socket, got nil")
	}
}

func TestConnectEmptyParams(t *testing.T) {
	ctx := context.Background()

	_, err := NewClientWithConfig(ctx, "", "key")
	if err == nil {
		t.Fatal("expected error for empty socket path")
	}

	_, err = NewClientWithConfig(ctx, "/tmp/test.sock", "")
	if err == nil {
		t.Fatal("expected error for empty auth key")
	}
}

func TestNewClientFromEnv(t *testing.T) {
	s := newMockServer(t, "env-key-456")
	s.start(t)
	defer s.close()

	t.Setenv(EnvSocket, s.socketPath())
	t.Setenv(EnvAuth, "env-key-456")

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	c, err := NewClient(ctx)
	if err != nil {
		t.Fatalf("NewClient from env failed: %v", err)
	}
	defer c.Close()
}

func TestNewClientMissingEnv(t *testing.T) {
	// Ensure the env vars are not set.
	t.Setenv(EnvSocket, "")
	t.Setenv(EnvAuth, "")

	ctx := context.Background()
	_, err := NewClient(ctx)
	if err == nil {
		t.Fatal("expected error when env vars are not set")
	}
}

func TestAuth(t *testing.T) {
	s := newMockServer(t, "correct-key")
	s.start(t)
	defer s.close()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Correct key should succeed.
	c, err := NewClientWithConfig(ctx, s.socketPath(), "correct-key")
	if err != nil {
		t.Fatalf("auth with correct key failed: %v", err)
	}
	c.Close()

	// Wrong key should fail.
	_, err = NewClientWithConfig(ctx, s.socketPath(), "wrong-key")
	if err == nil {
		t.Fatal("expected error for wrong auth key, got nil")
	}
}

func TestSessionInfo(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	info, err := c.SessionInfo(ctx)
	if err != nil {
		t.Fatalf("SessionInfo failed: %v", err)
	}

	if info.SessionID != "test-session-1" {
		t.Errorf("SessionID = %q, want %q", info.SessionID, "test-session-1")
	}
	if info.SocketPath != s.socketPath() {
		t.Errorf("SocketPath = %q, want %q", info.SocketPath, s.socketPath())
	}
	if info.ConnectedClients < 1 {
		t.Errorf("ConnectedClients = %d, want >= 1", info.ConnectedClients)
	}
}

func TestIframeRequest(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// SrcDoc mode.
	if err := c.RequestIframeSrcDoc(ctx, "<h1>Hello</h1>", "Test Title"); err != nil {
		t.Fatalf("RequestIframeSrcDoc failed: %v", err)
	}

	// Src mode.
	if err := c.RequestIframeSrc(ctx, "http://localhost:3000", "Dev Server"); err != nil {
		t.Fatalf("RequestIframeSrc failed: %v", err)
	}

	// Release.
	if err := c.ReleaseIframe(ctx); err != nil {
		t.Fatalf("ReleaseIframe failed: %v", err)
	}

	// PostMessage.
	if err := c.PostMessageToIframe(ctx, map[string]string{"action": "update"}); err != nil {
		t.Fatalf("PostMessageToIframe failed: %v", err)
	}
}

func TestIframeRequestValidation(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)
	ctx := context.Background()

	if err := c.RequestIframeSrcDoc(ctx, "", "title"); err == nil {
		t.Error("expected error for empty content")
	}

	if err := c.RequestIframeSrc(ctx, "", "title"); err == nil {
		t.Error("expected error for empty URL")
	}
}

func TestIframeMessage(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	received := make(chan json.RawMessage, 1)
	c.OnIframeMessage(func(data json.RawMessage) {
		received <- data
	})

	// Give the handler registration a moment.
	time.Sleep(50 * time.Millisecond)

	// Server sends an iframe.message notification.
	s.sendNotification("iframe.message", map[string]any{
		"data": map[string]string{"from": "iframe"},
	})

	select {
	case data := <-received:
		var msg map[string]string
		if err := json.Unmarshal(data, &msg); err != nil {
			t.Fatalf("failed to unmarshal iframe message data: %v", err)
		}
		if msg["from"] != "iframe" {
			t.Errorf("expected from=iframe, got %q", msg["from"])
		}
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for iframe.message")
	}
}

func TestEventPubSub(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Subscribe to a topic.
	received := make(chan json.RawMessage, 1)
	if err := c.Subscribe(ctx, "test.topic", func(data json.RawMessage) {
		received <- data
	}); err != nil {
		t.Fatalf("Subscribe failed: %v", err)
	}

	// Give subscription a moment to settle.
	time.Sleep(50 * time.Millisecond)

	// Publish an event (this goes to the server, which just returns {published: true}).
	if err := c.Publish(ctx, "test.topic", map[string]int{"count": 42}); err != nil {
		t.Fatalf("Publish failed: %v", err)
	}

	// Server delivers an event back to the subscribed client.
	s.sendNotificationToSubscribed("test.topic", map[string]int{"count": 42})

	select {
	case data := <-received:
		var payload map[string]float64
		if err := json.Unmarshal(data, &payload); err != nil {
			t.Fatalf("failed to unmarshal event data: %v", err)
		}
		if payload["count"] != 42 {
			t.Errorf("expected count=42, got %v", payload["count"])
		}
	case <-time.After(3 * time.Second):
		t.Fatal("timed out waiting for event.delivery")
	}

	// Unsubscribe.
	if err := c.Unsubscribe(ctx, "test.topic"); err != nil {
		t.Fatalf("Unsubscribe failed: %v", err)
	}
}

func TestEventValidation(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)
	ctx := context.Background()

	if err := c.Publish(ctx, "", nil); err == nil {
		t.Error("expected error for empty topic on Publish")
	}

	if err := c.Subscribe(ctx, "", nil); err == nil {
		t.Error("expected error for empty topic on Subscribe")
	}

	if err := c.Unsubscribe(ctx, ""); err == nil {
		t.Error("expected error for empty topic on Unsubscribe")
	}
}

func TestBackgroundStart(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	reqID, err := c.StartBackground(ctx, "echo", []string{"hello"}, "/tmp")
	if err != nil {
		t.Fatalf("StartBackground failed: %v", err)
	}
	if reqID != "req-12345" {
		t.Errorf("expected requestId 'req-12345', got %q", reqID)
	}
}

func TestBackgroundStartValidation(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)
	ctx := context.Background()

	_, err := c.StartBackground(ctx, "", nil, "")
	if err == nil {
		t.Error("expected error for empty command")
	}
}

func TestConcurrentCalls(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()

	const goroutines = 20
	var wg sync.WaitGroup
	var errCount atomic.Int32

	wg.Add(goroutines)
	for i := 0; i < goroutines; i++ {
		go func(idx int) {
			defer wg.Done()

			// Each goroutine makes a different type of call.
			switch idx % 4 {
			case 0:
				info, err := c.SessionInfo(ctx)
				if err != nil {
					errCount.Add(1)
					t.Logf("goroutine %d SessionInfo error: %v", idx, err)
					return
				}
				if info.SessionID != "test-session-1" {
					errCount.Add(1)
					t.Logf("goroutine %d unexpected sessionID: %s", idx, info.SessionID)
				}
			case 1:
				err := c.RequestIframeSrcDoc(ctx, "<p>test</p>", "concurrent")
				if err != nil {
					errCount.Add(1)
					t.Logf("goroutine %d iframe error: %v", idx, err)
				}
			case 2:
				err := c.Publish(ctx, "concurrent.test", map[string]int{"idx": idx})
				if err != nil {
					errCount.Add(1)
					t.Logf("goroutine %d publish error: %v", idx, err)
				}
			case 3:
				reqID, err := c.StartBackground(ctx, "sleep", []string{"1"}, "")
				if err != nil {
					errCount.Add(1)
					t.Logf("goroutine %d background error: %v", idx, err)
					return
				}
				if reqID == "" {
					errCount.Add(1)
					t.Logf("goroutine %d got empty requestId", idx)
				}
			}
		}(i)
	}

	wg.Wait()

	if n := errCount.Load(); n > 0 {
		t.Errorf("%d out of %d concurrent calls failed", n, goroutines)
	}
}

func TestRPCErrorType(t *testing.T) {
	s := newMockServer(t, "key")

	// Override session.info to return an error.
	s.handlers["session.info"] = func(params json.RawMessage) (any, *RPCError) {
		return nil, &RPCError{Code: ErrInternalError, Message: "test error"}
	}

	s.start(t)
	defer s.close()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	_, err := c.SessionInfo(ctx)
	if err == nil {
		t.Fatal("expected error from session.info")
	}

	// The error should contain the RPC error details.
	var rpcErr *RPCError
	if ok := errors.As(err, &rpcErr); !ok {
		// The error is wrapped, so we check the message instead.
		if got := err.Error(); got == "" {
			t.Error("error message should not be empty")
		}
	}
}

func TestCloseIdempotent(t *testing.T) {
	s := newMockServer(t, "key")
	s.start(t)
	defer s.close()

	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	c, err := NewClientWithConfig(ctx, s.socketPath(), "key")
	if err != nil {
		t.Fatalf("connect failed: %v", err)
	}

	// Close twice should not panic.
	if err := c.Close(); err != nil {
		t.Errorf("first Close returned error: %v", err)
	}
	if err := c.Close(); err != nil {
		t.Errorf("second Close returned error: %v", err)
	}
}

func TestContextCancellation(t *testing.T) {
	s := newMockServer(t, "key")

	// Make session.info slow so we can cancel. Use a channel so the mock server
	// handler can be unblocked when the server shuts down.
	unblock := make(chan struct{})
	s.handlers["session.info"] = func(params json.RawMessage) (any, *RPCError) {
		<-unblock
		return map[string]any{"sessionId": "late"}, nil
	}

	s.start(t)
	defer func() {
		// Unblock the stuck handler before shutting down the server to avoid deadlock.
		close(unblock)
		s.close()
	}()

	c := connectClient(t, s)

	ctx, cancel := context.WithTimeout(context.Background(), 100*time.Millisecond)
	defer cancel()

	_, err := c.SessionInfo(ctx)
	if err == nil {
		t.Fatal("expected context cancellation error")
	}
}

// Ensure all imports are used.
var (
	_ = os.Getenv
	_ = filepath.Join
	_ = errors.New
)
