package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"strings"
	"sync"
	"testing"
	"time"
)

// fakeBrowserWatch answers browser.watch (or refuses it) and plays back notifications, then times out.
type fakeBrowserWatch struct {
	mu     sync.Mutex
	method string
	params map[string]any
	reply  string
	err    error
	notes  chan Notification
	closed bool
}

func newFakeBrowserWatch(reply string, notes ...Notification) *fakeBrowserWatch {
	f := &fakeBrowserWatch{reply: reply, notes: make(chan Notification, 1024)}
	for _, n := range notes {
		f.notes <- n
	}
	return f
}

func (f *fakeBrowserWatch) Call(method string, params any) (json.RawMessage, error) {
	f.mu.Lock()
	defer f.mu.Unlock()
	raw, _ := json.Marshal(params)
	f.method = method
	_ = json.Unmarshal(raw, &f.params)
	if f.err != nil {
		return nil, f.err
	}
	return json.RawMessage(f.reply), nil
}

func (f *fakeBrowserWatch) NextNotification(timeout time.Duration) (Notification, error) {
	if timeout <= 0 {
		n, ok := <-f.notes
		if !ok {
			return Notification{}, errors.New("closed")
		}
		return n, nil
	}
	select {
	case n, ok := <-f.notes:
		if !ok {
			return Notification{}, errors.New("closed")
		}
		return n, nil
	case <-time.After(timeout):
		return Notification{}, ErrWaitTimeout
	}
}

func (f *fakeBrowserWatch) Close() error {
	f.mu.Lock()
	defer f.mu.Unlock()
	if !f.closed {
		f.closed = true
		close(f.notes)
	}
	return nil
}

func bl(watchID, event string) Notification {
	return Notification{Method: "browser.watchEvent", Params: json.RawMessage(`{"watchId":"` + watchID + `","event":` + event + `}`)}
}

const (
	bwReply     = `{"watchId":"bw-1","panelId":"browser-1","url":"http://localhost:5173/","loadState":"complete","types":["console"],"bodies":false}`
	bwStart     = `{"type":"start","seq":1,"at":1,"panelId":"browser-1","types":["console","errors","nav","network"],"bodies":false,"url":"http://localhost:5173/","loadState":"complete"}`
	bwConsole   = `{"type":"console","seq":2,"at":2,"level":"warn","text":"careful","repeat":3}`
	bwRequest   = `{"type":"request","seq":3,"at":3,"id":"r1","method":"GET","url":"http://localhost:5173/api","initiator":"fetch"}`
	bwResponse  = `{"type":"response","seq":4,"at":4,"id":"r1","method":"GET","url":"http://localhost:5173/api","initiator":"fetch","status":200,"durationMs":40,"size":2048}`
	bwError     = `{"type":"error","seq":5,"at":5,"kind":"error","message":"TypeError: x","source":{"url":"http://localhost:5173/app.js","line":3,"col":4}}`
	bwNav       = `{"type":"nav","seq":6,"at":6,"kind":"push","url":"http://localhost:5173/home"}`
	bwResync    = `{"type":"resync","seq":12,"at":7,"reason":"gap","lost":5,"url":"http://localhost:5173/home","loadState":"complete"}`
	bwClosed    = `{"type":"closed","seq":13,"at":8,"reason":"panel-closed"}`
	bwNetFailed = `{"type":"response","seq":9,"at":9,"id":"r2","method":"POST","url":"http://h/x","status":0,"error":"network error"}`
)

func TestBrowserWatchJSON_PrintsItsOwnLinesAsSent_AndEndsAtClosed(t *testing.T) {
	f := newFakeBrowserWatch(bwReply,
		Notification{Method: "events.event", Params: json.RawMessage(`{}`)},
		bl("someone-else", bwConsole),
		bl("bw-1", bwStart), bl("bw-1", bwConsole), bl("bw-1", bwRequest), bl("bw-1", bwResponse),
		bl("bw-1", bwResync), bl("bw-1", bwClosed),
		bl("bw-1", bwConsole), // never read: closed is the end
	)
	var out, errOut bytes.Buffer
	code := runBrowserWatch(f, []string{"--panel", "browser-1", "--json", "--types", "console,network", "--bodies"}, &out, &errOut)
	if code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if f.method != "browser.watch" || f.params["panelId"] != "browser-1" || f.params["bodies"] != true {
		t.Fatalf("call %s %v", f.method, f.params)
	}
	if types, _ := f.params["types"].([]any); len(types) != 2 || types[0] != "console" || types[1] != "network" {
		t.Fatalf("types %v", f.params["types"])
	}
	lines := strings.Split(strings.TrimSpace(out.String()), "\n")
	want := []string{bwStart, bwConsole, bwRequest, bwResponse, bwResync, bwClosed}
	if len(lines) != len(want) {
		t.Fatalf("got %d lines:\n%s", len(lines), out.String())
	}
	for i := range want {
		if lines[i] != want[i] {
			t.Errorf("line %d:\n got %s\nwant %s", i, lines[i], want[i])
		}
	}
}

func TestBrowserWatchWithoutFlags_AsksForEverything(t *testing.T) {
	f := newFakeBrowserWatch(bwReply, bl("bw-1", bwStart), bl("bw-1", bwClosed))
	var out, errOut bytes.Buffer
	if code := runBrowserWatch(f, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	if len(f.params) != 0 {
		t.Fatalf("a bare watch sends no filters, got %v", f.params)
	}
}

func TestBrowserWatchHuman_OneReadableRowPerLine(t *testing.T) {
	f := newFakeBrowserWatch(bwReply, bl("bw-1", bwStart), bl("bw-1", bwConsole), bl("bw-1", bwRequest),
		bl("bw-1", bwResponse), bl("bw-1", bwError), bl("bw-1", bwNav), bl("bw-1", bwNetFailed), bl("bw-1", bwResync), bl("bw-1", bwClosed))
	var out, errOut bytes.Buffer
	if code := runBrowserWatch(f, nil, &out, &errOut); code != 0 {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	got := strings.TrimSpace(out.String())
	want := strings.Join([]string{
		"== watching browser-1  http://localhost:5173/ (complete)",
		"[warn] careful  (x3)",
		"-> GET http://localhost:5173/api",
		"<- 200 GET http://localhost:5173/api 40ms 2.0kB",
		"[uncaught] TypeError: x  (http://localhost:5173/app.js:3:4)",
		"== nav push http://localhost:5173/home",
		"<- ERR POST http://h/x: network error",
		"!! resync (gap, lost 5) at http://localhost:5173/home",
		"== closed (panel-closed)",
	}, "\n")
	if got != want {
		t.Fatalf("got:\n%s\nwant:\n%s", got, want)
	}
}

func TestBrowserWatch_RefusesAnUnknownType_WithoutAsking(t *testing.T) {
	f := newFakeBrowserWatch(bwReply)
	var out, errOut bytes.Buffer
	if code := runBrowserWatch(f, []string{"--types", "console,cookies"}, &out, &errOut); code != 1 {
		t.Fatalf("exit %d", code)
	}
	if f.method != "" || !strings.Contains(errOut.String(), `unknown type "cookies"`) {
		t.Fatalf("method %q, stderr %q", f.method, errOut.String())
	}
}

func TestBrowserWatch_NoSuchPanelIsExit125_AndARefusalSaysItsReason(t *testing.T) {
	f := newFakeBrowserWatch("")
	f.err = &RPCError{Code: -32602, Message: "The window has nothing that matches", Data: json.RawMessage(`{"reason":"not-found"}`)}
	var out, errOut bytes.Buffer
	if code := runBrowserWatch(f, []string{"--panel", "nope"}, &out, &errOut); code != exitNotFound {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
	f.err = &RPCError{Code: -32602, Message: "No BeagleTerm window is attached to this host", Data: json.RawMessage(`{"reason":"no-window"}`)}
	errOut.Reset()
	if code := runBrowserWatch(f, nil, &out, &errOut); code != 1 || !strings.Contains(errOut.String(), "(no-window)") {
		t.Fatalf("exit %d: %s", code, errOut.String())
	}
}

func TestBrowserWatch_TimeoutAndCount(t *testing.T) {
	f := newFakeBrowserWatch(bwReply, bl("bw-1", bwStart))
	var out, errOut bytes.Buffer
	if code := runBrowserWatch(f, []string{"--timeout", "0.05"}, &out, &errOut); code != exitTimedOut {
		t.Fatalf("exit %d", code)
	}
	f = newFakeBrowserWatch(bwReply, bl("bw-1", bwStart), bl("bw-1", bwConsole), bl("bw-1", bwRequest))
	out.Reset()
	if code := runBrowserWatch(f, []string{"--count", "2", "--json"}, &out, &errOut); code != 0 {
		t.Fatalf("exit %d", code)
	}
	if n := len(strings.Split(strings.TrimSpace(out.String()), "\n")); n != 2 {
		t.Fatalf("--count 2 printed %d lines", n)
	}
}

// ---- the MCP long-poll -------------------------------------------------------------------------

func newTestPool() *bwPool { return &bwPool{sessions: map[string]*bwSession{}, now: time.Now} }

func TestBrowserWatchMCP_FirstCallReturnsTheStart_LaterCallsReturnWhatArrivedSince(t *testing.T) {
	pool := newTestPool()
	f := newFakeBrowserWatch(bwReply, bl("bw-1", bwStart))
	dials := 0
	dial := func() (bwConn, error) { dials++; return f, nil }
	params := bwParams("browser-1", []string{"console"}, false)

	s, err := pool.session("k", dial, params)
	if err != nil {
		t.Fatal(err)
	}
	r := s.collect(2*time.Second, 20*time.Millisecond, time.Now())
	if len(r.Events) != 1 || !strings.Contains(string(r.Events[0]), `"type":"start"`) || r.PanelID != "browser-1" {
		t.Fatalf("first call: %+v", r)
	}

	// Lines that arrive between calls are kept for the next one.
	f.notes <- bl("bw-1", bwConsole)
	f.notes <- bl("bw-1", bwRequest)
	time.Sleep(50 * time.Millisecond)
	s2, _ := pool.session("k", dial, params)
	if s2 != s || dials != 1 {
		t.Fatalf("the same key must reuse its subscription (dials %d)", dials)
	}
	r = s2.collect(2*time.Second, 20*time.Millisecond, time.Now())
	if len(r.Events) != 2 {
		t.Fatalf("second call: %d events", len(r.Events))
	}

	// Nothing new: the call waits, then says it timed out.
	r = s2.collect(30*time.Millisecond, 10*time.Millisecond, time.Now())
	if !r.TimedOut || len(r.Events) != 0 {
		t.Fatalf("idle call: %+v", r)
	}

	f.notes <- bl("bw-1", bwClosed)
	r = s2.collect(2*time.Second, 20*time.Millisecond, time.Now())
	if !r.Closed || len(r.Events) != 1 {
		t.Fatalf("closing call: %+v", r)
	}
	if f.params["panelId"] != "browser-1" {
		t.Fatalf("params %v", f.params)
	}
}

func TestBrowserWatchMCP_ABufferNobodyCollects_IsBoundedAndCountsWhatItDropped(t *testing.T) {
	pool := newTestPool()
	f := newFakeBrowserWatch(bwReply)
	for i := 0; i < bwBuffer+25; i++ {
		f.notes <- bl("bw-1", bwConsole)
	}
	s, err := pool.session("k", func() (bwConn, error) { return f, nil }, nil)
	if err != nil {
		t.Fatal(err)
	}
	deadline := time.Now().Add(5 * time.Second)
	for {
		s.mu.Lock()
		n, lost := len(s.buf), s.lost
		s.mu.Unlock()
		if lost == 25 && n == bwBuffer {
			break
		}
		if time.Now().After(deadline) {
			t.Fatalf("buffer %d lost %d", n, lost)
		}
		time.Sleep(5 * time.Millisecond)
	}
	r := s.collect(time.Second, 10*time.Millisecond, time.Now())
	if len(r.Events) != bwBuffer || r.Lost != 25 {
		t.Fatalf("collected %d lost %d", len(r.Events), r.Lost)
	}
}

func TestBrowserWatchMCP_ARefusedWatchIsAnError_AndIdleSessionsAreDropped(t *testing.T) {
	pool := newTestPool()
	refused := newFakeBrowserWatch("")
	refused.err = &RPCError{Code: -32602, Message: "No BeagleTerm window is attached to this host", Data: json.RawMessage(`{"reason":"no-window"}`)}
	if _, err := pool.session("k", func() (bwConn, error) { return refused, nil }, nil); err == nil {
		t.Fatal("a refused watch must be an error")
	}
	if !refused.closed {
		t.Fatal("a refused watch's connection is closed")
	}

	now := time.Now()
	pool.now = func() time.Time { return now }
	old := newFakeBrowserWatch(bwReply)
	if _, err := pool.session("old", func() (bwConn, error) { return old, nil }, nil); err != nil {
		t.Fatal(err)
	}
	now = now.Add(bwIdle + time.Minute)
	if _, err := pool.session("new", func() (bwConn, error) { return newFakeBrowserWatch(bwReply), nil }, nil); err != nil {
		t.Fatal(err)
	}
	pool.mu.Lock()
	_, kept := pool.sessions["old"]
	pool.mu.Unlock()
	if kept || !old.closed {
		t.Fatal("a session idle past bwIdle is dropped and its connection closed")
	}
}

func TestUIBrowserWatch_IsAVerbOfTheUITool_NotAToolOfItsOwn(t *testing.T) {
	for _, tool := range mcpTools() {
		if tool.Name == "browser_watch" {
			t.Fatal("watch belongs in ui, not its own tool")
		}
	}
	help := uiHelp("browser")
	if !strings.Contains(help, " watch(types,bodies,wait_seconds,panel)ro") {
		t.Fatalf("browser help lacks watch: %s", help)
	}
	if _, err := uiHandle(nil, map[string]any{"domain": "browser", "cmd": "watch", "args": map[string]any{"types": []any{"cookies"}}}); err == nil ||
		!strings.Contains(err.Error(), "cookies") {
		t.Fatalf("an unknown type is refused before dialing: %v", err)
	}
}
