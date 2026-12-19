package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// `beaglectl browser watch` and the MCP ui {domain:"browser", cmd:"watch"}: a push subscription to one browser panel's
// console output, uncaught errors, network requests and navigations (docs/features/browser-watch.md).
// The window collects, this host's daemon subscribes and fans out (browser.watch / browser.watchEvent /
// browser.unwatch); this file subscribes and prints. Each line has a seq; a jump in seq is always
// followed by a resync line, and the stream ends with closed.

// browserWatchTypes are the groups --types accepts, in the order help lists them.
var browserWatchTypes = []string{"console", "errors", "network", "nav"}

// bwLine is the part of a watch line the client reads; --json prints the line as the daemon sent it.
type bwLine struct {
	Type       string    `json:"type"`
	Seq        int64     `json:"seq"`
	At         int64     `json:"at"`
	PanelID    string    `json:"panelId,omitempty"`
	URL        string    `json:"url,omitempty"`
	Title      string    `json:"title,omitempty"`
	LoadState  string    `json:"loadState,omitempty"`
	Level      string    `json:"level,omitempty"`
	Text       string    `json:"text,omitempty"`
	Kind       string    `json:"kind,omitempty"`
	Message    string    `json:"message,omitempty"`
	Source     *bwSource `json:"source,omitempty"`
	Repeat     int       `json:"repeat,omitempty"`
	ID         string    `json:"id,omitempty"`
	Method     string    `json:"method,omitempty"`
	Initiator  string    `json:"initiator,omitempty"`
	Status     *int      `json:"status,omitempty"`
	DurationMs *float64  `json:"durationMs,omitempty"`
	Size       *int64    `json:"size,omitempty"`
	Error      string    `json:"error,omitempty"`
	State      string    `json:"state,omitempty"`
	Reason     string    `json:"reason,omitempty"`
	Lost       int64     `json:"lost,omitempty"`
}

type bwSource struct {
	URL  string `json:"url,omitempty"`
	Line int    `json:"line,omitempty"`
	Col  int    `json:"col,omitempty"`
}

// bwParams are browser.watch's params from the CLI's flags or the MCP tool's arguments.
func bwParams(panel string, types []string, bodies bool) map[string]any {
	p := map[string]any{}
	if panel != "" {
		p["panelId"] = panel
	}
	if len(types) > 0 {
		p["types"] = types
	}
	if bodies {
		p["bodies"] = true
	}
	return p
}

// parseBrowserTypes splits a --types list and refuses a group the daemon does not know.
func parseBrowserTypes(s string) ([]string, error) {
	if strings.TrimSpace(s) == "" {
		return nil, nil
	}
	var out []string
	for _, t := range strings.Split(s, ",") {
		t = strings.TrimSpace(t)
		if t == "" {
			continue
		}
		known := false
		for _, k := range browserWatchTypes {
			known = known || k == t
		}
		if !known {
			return nil, fmt.Errorf("unknown type %q (use %s)", t, strings.Join(browserWatchTypes, ","))
		}
		out = append(out, t)
	}
	return out, nil
}

// startBrowserWatch asks the daemon to watch a panel and returns the watch id and the panel it resolved.
func startBrowserWatch(c eventsConn, params map[string]any) (string, string, error) {
	raw, err := c.Call("browser.watch", params)
	if err != nil {
		return "", "", err
	}
	var r struct {
		WatchID string `json:"watchId"`
		PanelID string `json:"panelId"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		return "", "", err
	}
	if r.WatchID == "" {
		return "", "", errors.New("the daemon did not start a watch (too old for browser watch?)")
	}
	return r.WatchID, r.PanelID, nil
}

// nextBrowserLine reads the next line of one watch, skipping every other notification on the connection.
func nextBrowserLine(c eventsConn, watchID string, timeout time.Duration) (json.RawMessage, *bwLine, error) {
	deadline := time.Now().Add(timeout)
	for {
		left := time.Duration(0)
		if timeout > 0 {
			if left = time.Until(deadline); left <= 0 {
				return nil, nil, ErrWaitTimeout
			}
		}
		n, err := c.NextNotification(left)
		if err != nil {
			return nil, nil, err
		}
		if n.Method != "browser.watchEvent" {
			continue
		}
		var p struct {
			WatchID string          `json:"watchId"`
			Event   json.RawMessage `json:"event"`
		}
		if json.Unmarshal(n.Params, &p) != nil || p.WatchID != watchID {
			continue
		}
		var l bwLine
		if err := json.Unmarshal(p.Event, &l); err != nil {
			return nil, nil, err
		}
		return p.Event, &l, nil
	}
}

func humanSize(n int64) string {
	switch {
	case n >= 1<<20:
		return fmt.Sprintf("%.1fMB", float64(n)/(1<<20))
	case n >= 1<<10:
		return fmt.Sprintf("%.1fkB", float64(n)/(1<<10))
	}
	return fmt.Sprintf("%dB", n)
}

// browserHumanLine renders one watch line for a person; "" for a line not worth a row.
func browserHumanLine(l *bwLine) string {
	switch l.Type {
	case "start":
		return fmt.Sprintf("== watching %s  %s (%s)", l.PanelID, l.URL, l.LoadState)
	case "console":
		s := fmt.Sprintf("[%s] %s", l.Level, l.Text)
		if l.Repeat > 1 {
			s += fmt.Sprintf("  (x%d)", l.Repeat)
		}
		return s
	case "error":
		s := "[uncaught] " + l.Message
		if l.Kind == "unhandledrejection" {
			s = "[unhandled rejection] " + l.Message
		}
		if l.Source != nil && l.Source.URL != "" {
			s += fmt.Sprintf("  (%s:%d:%d)", l.Source.URL, l.Source.Line, l.Source.Col)
		}
		return s
	case "request":
		return fmt.Sprintf("-> %s %s", l.Method, l.URL)
	case "response":
		status := "ERR"
		if l.Status != nil && *l.Status > 0 {
			status = strconv.Itoa(*l.Status)
		}
		s := fmt.Sprintf("<- %s %s %s", status, l.Method, l.URL)
		if l.DurationMs != nil {
			s += fmt.Sprintf(" %.0fms", *l.DurationMs)
		}
		if l.Size != nil && *l.Size > 0 {
			s += " " + humanSize(*l.Size)
		}
		if l.Error != "" {
			s += ": " + l.Error
		}
		return s
	case "nav":
		return fmt.Sprintf("== nav %s %s", l.Kind, l.URL)
	case "load":
		return fmt.Sprintf("== load %s %s", l.State, l.URL)
	case "resync":
		s := "!! resync (" + l.Reason
		if l.Lost > 0 {
			s += fmt.Sprintf(", lost %d", l.Lost)
		}
		return s + ") at " + l.URL
	case "closed":
		return "== closed (" + l.Reason + ")"
	}
	return ""
}

// cmdBrowserWatch is `beaglectl browser watch`; it returns the exit status.
func cmdBrowserWatch(args []string) int {
	host, args := takeStringFlag(args, "--host")
	if host == "" {
		host = os.Getenv("BEAGLE_HOST")
	}
	client, err := connectForOp(host)
	if err != nil {
		fmt.Fprintln(os.Stderr, "beaglectl: "+err.Error())
		return 1
	}
	defer client.Close()
	// A watch lasts as long as the panel: it is not a request, and no heartbeat covers it.
	client.silence = 0
	return runBrowserWatch(client, args, os.Stdout, os.Stderr)
}

// runBrowserWatch is `browser watch` once connected. Exit 0 when the panel's stream closes or after
// --count lines, 124 on --timeout, 125 when there is no such panel.
func runBrowserWatch(c eventsConn, args []string, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return code
	}
	asJSON := hasFlag(args, "--json")
	bodies := hasFlag(args, "--bodies")
	args = dropFlag(dropFlag(args, "--json"), "--bodies")
	panel, args := takeStringFlag(args, "--panel")
	typesArg, args := takeStringFlag(args, "--types")
	countArg, args := takeStringFlag(args, "--count")
	timeoutArg, args := takeStringFlag(args, "--timeout")
	if len(args) != 0 {
		return fail(1, "usage: beaglectl browser watch [--panel id] [--json] [--types console,errors,network,nav] [--bodies] [--count N] [--timeout s]")
	}
	types, err := parseBrowserTypes(typesArg)
	if err != nil {
		return fail(1, "%s", err)
	}
	count := 0
	if countArg != "" {
		n, err := strconv.Atoi(countArg)
		if err != nil || n < 1 {
			return fail(1, "--count wants a positive number")
		}
		count = n
	}
	var timeout time.Duration
	if timeoutArg != "" {
		s, err := strconv.ParseFloat(timeoutArg, 64)
		if err != nil || s <= 0 {
			return fail(1, "--timeout wants seconds")
		}
		timeout = time.Duration(s * float64(time.Second))
	}

	watchID, _, err := startBrowserWatch(c, bwParams(panel, types, bodies))
	if err != nil {
		var rpcErr *RPCError
		if errors.As(err, &rpcErr) {
			msg, code := describeWindowError(err)
			if rpcErr.Code == -32601 {
				msg = "this host's session server does not know browser.watch yet; reconnect from the window to update it"
			}
			return fail(code, "%s", msg)
		}
		return fail(1, "%s", err)
	}
	deadline := time.Now().Add(timeout)
	for seen := 0; count == 0 || seen < count; seen++ {
		left := time.Duration(0)
		if timeout > 0 {
			if left = time.Until(deadline); left <= 0 {
				return exitTimedOut
			}
		}
		raw, l, err := nextBrowserLine(c, watchID, left)
		if errors.Is(err, ErrWaitTimeout) {
			return exitTimedOut
		}
		if err != nil {
			return fail(1, "watch ended: %s", err)
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
		} else if s := browserHumanLine(l); s != "" {
			fmt.Fprintln(out, s)
		}
		if l.Type == "closed" {
			return 0
		}
	}
	return 0
}

// ---- MCP: ui browser watch, a long-poll over a subscription this server keeps ---------------------

// A tool call has no stream, so the MCP server holds the subscription between calls: the first call
// starts it, and each call returns what arrived since the previous one (waiting for something when
// nothing has). A session nobody has asked for in bwIdle is dropped, so an agent that walked away
// leaves nothing running.
const (
	bwBuffer      = 500
	bwMaxSessions = 8
	bwIdle        = 10 * time.Minute
)

// bwConn is the connection a session owns: watch calls, notifications, and its own close.
type bwConn interface {
	eventsConn
	Close() error
}

type bwSession struct {
	key      string
	conn     bwConn
	watchID  string
	panelID  string
	mu       sync.Mutex
	buf      []json.RawMessage
	lost     int64 // lines dropped here because nobody collected them in time
	closed   bool  // the stream ended (closed line, or the connection broke)
	lastUsed time.Time
	wake     chan struct{}
}

type bwPool struct {
	mu       sync.Mutex
	sessions map[string]*bwSession
	now      func() time.Time
}

var browserWatches = &bwPool{sessions: map[string]*bwSession{}, now: time.Now}

func (s *bwSession) read() {
	for {
		raw, l, err := nextBrowserLine(s.conn, s.watchID, 0)
		s.mu.Lock()
		if err != nil {
			s.closed = true
		} else {
			if len(s.buf) >= bwBuffer {
				s.buf = s.buf[1:]
				s.lost++
			}
			s.buf = append(s.buf, raw)
			if l.Type == "closed" {
				s.closed = true
			}
		}
		done := s.closed
		s.mu.Unlock()
		select {
		case s.wake <- struct{}{}:
		default:
		}
		if done {
			_ = s.conn.Close()
			return
		}
	}
}

// session returns the live subscription for key, starting one with dial when there is none.
func (p *bwPool) session(key string, dial func() (bwConn, error), params map[string]any) (*bwSession, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	now := p.now()
	for k, s := range p.sessions {
		s.mu.Lock()
		stale := s.closed || now.Sub(s.lastUsed) > bwIdle
		s.mu.Unlock()
		if stale && k != key {
			_ = s.conn.Close()
			delete(p.sessions, k)
		}
	}
	if s, ok := p.sessions[key]; ok {
		return s, nil
	}
	if len(p.sessions) >= bwMaxSessions {
		var oldest *bwSession
		for _, s := range p.sessions {
			if oldest == nil || s.lastUsed.Before(oldest.lastUsed) {
				oldest = s
			}
		}
		_ = oldest.conn.Close()
		delete(p.sessions, oldest.key)
	}
	c, err := dial()
	if err != nil {
		return nil, err
	}
	watchID, panelID, err := startBrowserWatch(c, params)
	if err != nil {
		_ = c.Close()
		return nil, rpcMessage(err)
	}
	s := &bwSession{key: key, conn: c, watchID: watchID, panelID: panelID, lastUsed: now, wake: make(chan struct{}, 1)}
	p.sessions[key] = s
	go s.read()
	return s, nil
}

func (p *bwPool) forget(s *bwSession) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.sessions[s.key] == s {
		delete(p.sessions, s.key)
	}
}

// bwResult is one ui browser watch call's answer.
type bwResult struct {
	WatchID  string            `json:"watchId"`
	PanelID  string            `json:"panelId"`
	Events   []json.RawMessage `json:"events"`
	Lost     int64             `json:"lost,omitempty"`
	Closed   bool              `json:"closed,omitempty"`
	TimedOut bool              `json:"timedOut,omitempty"`
}

// collect waits up to wait for the first line, then takes what follows within settle.
func (s *bwSession) collect(wait, settle time.Duration, now time.Time) *bwResult {
	take := func() (*bwResult, bool) {
		s.mu.Lock()
		defer s.mu.Unlock()
		s.lastUsed = now
		if len(s.buf) == 0 && !s.closed {
			return nil, false
		}
		r := &bwResult{WatchID: s.watchID, PanelID: s.panelID, Events: s.buf, Lost: s.lost, Closed: s.closed}
		s.buf, s.lost = nil, 0
		return r, true
	}
	got := &bwResult{WatchID: s.watchID, PanelID: s.panelID, Events: []json.RawMessage{}}
	merge := func(r *bwResult) {
		got.Events = append(got.Events, r.Events...)
		got.Lost += r.Lost
		got.Closed = got.Closed || r.Closed
	}
	if r, ok := take(); ok {
		merge(r)
	}
	if len(got.Events) == 0 && !got.Closed {
		timer := time.NewTimer(wait)
		defer timer.Stop()
		for len(got.Events) == 0 && !got.Closed {
			select {
			case <-s.wake:
				if r, ok := take(); ok {
					merge(r)
				}
			case <-timer.C:
				got.TimedOut = true
				return got
			}
		}
	}
	// Whatever arrives right behind it belongs to the same moment.
	deadline := time.After(settle)
	for !got.Closed {
		select {
		case <-s.wake:
			if r, ok := take(); ok {
				merge(r)
			}
			continue
		case <-deadline:
		}
		break
	}
	if r, ok := take(); ok {
		merge(r)
	}
	return got
}

// uiBrowserWatch is `ui {domain:"browser", cmd:"watch", args:{panel?, types?, bodies?, wait_seconds?}}`: the
// watch as a long-poll. Browser verbs live in the one ui tool (TestMCP_WindowAndBrowserAreOneUITool); this one
// is handled before the verb table because it keeps a subscription between calls instead of making one call.
// The first call starts watching and returns the start line at once; each later call with the same
// panel/types/bodies returns every line since the previous call, waiting up to wait_seconds for one.
func uiBrowserWatch(s *mcpServer, a, args map[string]any) (string, error) {
	types := strListArg(args, "types")
	if len(types) == 0 {
		if t := strArg(args, "types"); t != "" {
			types = strings.Split(t, ",")
		}
	}
	if _, err := parseBrowserTypes(strings.Join(types, ",")); err != nil {
		return "", err
	}
	sorted := append([]string(nil), types...)
	sort.Strings(sorted)
	wait := numArg(args, "wait_seconds", 30)
	if wait < 0 {
		wait = 0
	}
	if wait > 300 {
		wait = 300
	}
	if err := checkTargetIDs(args, []string{"panel", "panelId"}); err != nil {
		return "", err
	}
	panel := strArg(args, "panel")
	if panel == "" {
		panel = strArg(args, "panelId")
	}
	bodies := boolArg(args, "bodies")
	host := strArg(a, "host")
	key := host + "|" + panel + "|" + strings.Join(sorted, ",") + "|" + strconv.FormatBool(bodies)
	sess, err := browserWatches.session(key, func() (bwConn, error) {
		c, err := s.dial(host)
		if err != nil {
			return nil, err
		}
		c.silence = 0 // the subscription waits on the page, not on a request
		return c, nil
	}, bwParams(panel, types, bodies))
	if err != nil {
		msg, _ := describeWindowError(err)
		return "", errors.New(msg)
	}
	r := sess.collect(time.Duration(wait*float64(time.Second))+time.Millisecond, 150*time.Millisecond, browserWatches.now())
	if r.Closed {
		browserWatches.forget(sess)
	}
	out, err := json.Marshal(r)
	return string(out), err
}

// uiBrowserWatchSig is watch's entry in the ui help line for browser (ro: it only reads).
var uiBrowserWatchSig = uiVerbSig("watch", []string{"types", "bodies", "wait_seconds"}, nil, false, true, true, false)
