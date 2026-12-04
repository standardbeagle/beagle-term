package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"sort"
	"strconv"
	"strings"
	"time"
)

// `beaglectl term watch <id>` and the MCP terminal_watch: a read-only subscription to one terminal's
// screen (docs/features/term-watch.md). The daemon reads its own screen of the terminal and sends a
// snapshot, then deltas (changed rows, cursor, alternate screen), state changes and the exit, each with
// a sequence number; this file subscribes and prints. It never takes the terminal, and a watcher that
// reads slowly is resynchronised by the daemon (a snapshot), never waited for.

// watchLine is the part of a watch line the client reads; --json prints the line as the daemon sent it.
type watchLine struct {
	Type      string        `json:"type"`
	Seq       int64         `json:"seq"`
	Reason    string        `json:"reason,omitempty"`
	Lost      int64         `json:"lost,omitempty"`
	Rev       int64         `json:"rev,omitempty"`
	Cols      int           `json:"cols,omitempty"`
	Rows      int           `json:"rows,omitempty"`
	Alt       *bool         `json:"alt,omitempty"`
	Cursor    *watchCursor  `json:"cursor,omitempty"`
	Lines     []string      `json:"lines,omitempty"`
	Changes   []watchChange `json:"changes,omitempty"`
	State     string        `json:"state,omitempty"`
	From      string        `json:"from,omitempty"`
	ExitCode  *int          `json:"exitCode,omitempty"`
	ProcessID string        `json:"processId,omitempty"`
}

type watchCursor struct {
	Row     int  `json:"row"`
	Col     int  `json:"col"`
	Visible bool `json:"visible"`
}

type watchChange struct {
	Row  int    `json:"row"`
	Text string `json:"text"`
}

// startWatch asks the daemon to watch id and returns the watch id. A refusal keeps its reason.
func startWatch(c eventsConn, id string, styles bool) (string, int64, error) {
	params := map[string]any{"processId": id}
	if styles {
		params["styles"] = true
	}
	raw, err := c.Call("process.watch", params)
	if err != nil {
		return "", 0, err
	}
	var r struct {
		WatchID    string `json:"watchId"`
		IntervalMs int64  `json:"intervalMs"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		return "", 0, err
	}
	if r.WatchID == "" {
		return "", 0, errors.New("the daemon did not start a watch (too old for term watch?)")
	}
	return r.WatchID, r.IntervalMs, nil
}

// nextWatchLine reads the next line of one watch, skipping every other notification on the connection.
func nextWatchLine(c eventsConn, watchID string, timeout time.Duration) (json.RawMessage, *watchLine, error) {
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
		if n.Method != "process.watchEvent" {
			continue
		}
		var p struct {
			WatchID string          `json:"watchId"`
			Event   json.RawMessage `json:"event"`
		}
		if json.Unmarshal(n.Params, &p) != nil || p.WatchID != watchID {
			continue
		}
		var l watchLine
		if err := json.Unmarshal(p.Event, &l); err != nil {
			return nil, nil, err
		}
		return p.Event, &l, nil
	}
}

// watchScreen is the screen a client rebuilds from a snapshot and the deltas after it.
type watchScreen struct {
	Rev    int64
	Cols   int
	Rows   int
	Alt    bool
	Cursor watchCursor
	Lines  []string
	State  string
	Seq    int64
}

// apply folds one line into the screen and returns the rows it changed (nil for a snapshot: all of them).
func (s *watchScreen) apply(l *watchLine) []int {
	s.Seq = l.Seq
	switch l.Type {
	case "snapshot":
		s.Rev, s.Cols, s.Rows = l.Rev, l.Cols, l.Rows
		s.Lines = append([]string(nil), l.Lines...)
		if l.Alt != nil {
			s.Alt = *l.Alt
		}
		if l.Cursor != nil {
			s.Cursor = *l.Cursor
		}
		s.State = l.State
		return nil
	case "delta":
		s.Rev = l.Rev
		if l.Alt != nil {
			s.Alt = *l.Alt
		}
		if l.Cursor != nil {
			s.Cursor = *l.Cursor
		}
		rows := make([]int, 0, len(l.Changes))
		for _, ch := range l.Changes {
			for len(s.Lines) <= ch.Row {
				s.Lines = append(s.Lines, "")
			}
			s.Lines[ch.Row] = ch.Text
			rows = append(rows, ch.Row)
		}
		return rows
	case "state":
		s.State = l.State
	}
	return []int{}
}

// text is the screen as plain text, trailing blank rows and spaces trimmed (term read's shape).
func (s *watchScreen) text() string {
	lines := append([]string(nil), s.Lines...)
	for len(lines) > 0 && strings.TrimSpace(lines[len(lines)-1]) == "" {
		lines = lines[:len(lines)-1]
	}
	for i := range lines {
		lines[i] = strings.TrimRight(lines[i], " ")
	}
	return strings.Join(lines, "\n")
}

// watchHumanLine renders one watch line for a person.
func watchHumanLine(l *watchLine) string {
	switch l.Type {
	case "snapshot":
		var b strings.Builder
		head := fmt.Sprintf("== snapshot %dx%d (%s)", l.Cols, l.Rows, l.Reason)
		if l.Lost > 0 {
			head += fmt.Sprintf(" lost=%d", l.Lost)
		}
		if l.State != "" {
			head += " state=" + l.State
		}
		if l.Alt != nil && *l.Alt {
			head += " alt-screen"
		}
		b.WriteString(head)
		s := &watchScreen{}
		s.apply(l)
		if t := s.text(); t != "" {
			b.WriteString("\n" + t)
		}
		return b.String()
	case "delta":
		var parts []string
		for _, ch := range l.Changes {
			parts = append(parts, fmt.Sprintf("%3d| %s", ch.Row, strings.TrimRight(ch.Text, " ")))
		}
		if l.Alt != nil {
			parts = append(parts, fmt.Sprintf("-- alt-screen %v", *l.Alt))
		}
		return strings.Join(parts, "\n")
	case "state":
		from := l.From
		if from == "" {
			from = "?"
		}
		return fmt.Sprintf("-- state %s -> %s", from, l.State)
	case "exit":
		if l.ExitCode != nil {
			return fmt.Sprintf("-- exit %d", *l.ExitCode)
		}
		return "-- exit"
	}
	return ""
}

// runTermWatch is `term watch <id>` once connected; it returns the exit status. Exit 0 when the terminal
// exits or after --count lines, 124 on --timeout, 125 when there is no live terminal by that id.
func runTermWatch(c eventsConn, args []string, out, errOut io.Writer) int {
	fail := func(code int, format string, a ...any) int {
		fmt.Fprintf(errOut, "beaglectl: "+format+"\n", a...)
		return code
	}
	asJSON := hasFlag(args, "--json")
	styles := hasFlag(args, "--styles")
	args = dropFlag(dropFlag(args, "--json"), "--styles")
	countArg, args := takeStringFlag(args, "--count")
	timeoutArg, args := takeStringFlag(args, "--timeout")
	if len(args) != 1 || strings.HasPrefix(args[0], "--") {
		return fail(1, "usage: beaglectl term watch <id> [--json] [--styles] [--count N] [--timeout <s>]")
	}
	id := args[0]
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

	watchID, _, err := startWatch(c, id, styles)
	if err != nil {
		var rpcErr *RPCError
		if errors.As(err, &rpcErr) {
			if rpcErr.Reason() == "not-found" {
				return fail(exitNotFound, "%s", rpcErr.Message)
			}
			return fail(1, "%s", rpcErr.Message)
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
		raw, l, err := nextWatchLine(c, watchID, left)
		if errors.Is(err, ErrWaitTimeout) {
			return exitTimedOut
		}
		if err != nil {
			return fail(1, "watch ended: %s", err)
		}
		if asJSON {
			fmt.Fprintln(out, string(raw))
		} else if s := watchHumanLine(l); s != "" {
			fmt.Fprintln(out, s)
		}
		if l.Type == "exit" {
			return 0
		}
	}
	return 0
}

// watchResult is one terminal_watch call's answer: the screen as it now stands, what changed, and
// where to continue from.
type watchResult struct {
	Since       string       `json:"since"`
	Screen      string       `json:"screen"`
	Cols        int          `json:"cols"`
	Rows        int          `json:"rows"`
	Alt         bool         `json:"alt"`
	Cursor      watchCursor  `json:"cursor"`
	State       string       `json:"state,omitempty"`
	ChangedRows []int        `json:"changedRows"`
	Full        bool         `json:"full,omitempty"`
	StateFrom   string       `json:"stateFrom,omitempty"`
	Exited      *watchExited `json:"exited,omitempty"`
	TimedOut    bool         `json:"timedOut,omitempty"`
}

type watchExited struct {
	ExitCode *int `json:"exitCode,omitempty"`
}

// watchSince is the opaque position terminal_watch hands back: the daemon instance and the screen
// revision. A since from another daemon (a restart) never matches, so the caller gets the whole screen.
func watchSince(instance string, rev int64) string {
	return instance + ":" + strconv.FormatInt(rev, 10)
}

// collectWatch is the MCP long-poll. It subscribes and takes the snapshot; when since names exactly
// that screen, it waits up to wait for the first change, then takes what follows within settle.
func collectWatch(c eventsConn, id, since string, wait, settle time.Duration) (*watchResult, error) {
	raw, err := c.Call("process.watch", map[string]any{"processId": id})
	if err != nil {
		return nil, rpcMessage(err)
	}
	var r struct {
		WatchID          string `json:"watchId"`
		DaemonInstanceID string `json:"daemonInstanceId"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		return nil, err
	}
	_, first, err := nextWatchLine(c, r.WatchID, wait+settle)
	if errors.Is(err, ErrWaitTimeout) {
		return nil, errors.New("the daemon sent no snapshot")
	}
	if err != nil {
		return nil, err
	}
	scr := &watchScreen{}
	res := &watchResult{ChangedRows: []int{}}
	finish := func() *watchResult {
		res.Since = watchSince(r.DaemonInstanceID, scr.Rev)
		res.Screen, res.Cols, res.Rows, res.Alt, res.Cursor, res.State = scr.text(), scr.Cols, scr.Rows, scr.Alt, scr.Cursor, scr.State
		return res
	}
	if first.Type == "exit" {
		res.Exited = &watchExited{ExitCode: first.ExitCode}
		return finish(), nil
	}
	scr.apply(first)
	if since == "" || since != watchSince(r.DaemonInstanceID, scr.Rev) {
		res.Full = true
		return finish(), nil
	}

	changed := map[int]bool{}
	timeout := wait
	for {
		_, l, err := nextWatchLine(c, r.WatchID, timeout)
		if errors.Is(err, ErrWaitTimeout) {
			res.TimedOut = timeout == wait
			break
		}
		if err != nil {
			if timeout == wait {
				return nil, err
			}
			break
		}
		switch l.Type {
		case "exit":
			res.Exited = &watchExited{ExitCode: l.ExitCode}
		case "state":
			if res.StateFrom == "" {
				res.StateFrom = l.From
				if res.StateFrom == "" {
					res.StateFrom = "unknown"
				}
			}
		case "snapshot":
			res.Full = true
		}
		for _, row := range scr.apply(l) {
			changed[row] = true
		}
		if res.Exited != nil {
			break
		}
		timeout = settle
	}
	for row := range changed {
		res.ChangedRows = append(res.ChangedRows, row)
	}
	sort.Ints(res.ChangedRows)
	return finish(), nil
}

func termWatchMCPTool() mcpTool {
	return mcpTool{
		Name: "terminal_watch",
		Description: "Wait for a terminal's screen or state to change and get the screen back: the long-poll form of " +
			"`beaglectl term watch`. The first call (no since) returns the whole screen at once. Pass the since it " +
			"returns next time: the call then waits up to wait_seconds for the screen to change, the terminal to " +
			"change state (needs-input, working, idle) or to exit, and returns the screen with changedRows (0-based " +
			"rows that changed), cursor, state, and exited when it ended. full=true means the screen was resent whole " +
			"(the since was stale, or the daemon resynchronised). Read-only: it never takes the terminal.",
		InputSchema: schema(map[string]map[string]any{
			"id":           str("processId from terminal_list"),
			"since":        str("The since of your previous call; omit to get the screen at once."),
			"wait_seconds": num("How long to wait for a change (default 30, at most 300)."),
		}, "id"),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			id, err := requireStr(a, "id")
			if err != nil {
				return "", err
			}
			wait := numArg(a, "wait_seconds", 30)
			if wait < 0 {
				wait = 0
			}
			if wait > 300 {
				wait = 300
			}
			return s.withClient(a, func(c *Client) (string, error) {
				// The wait is ours, not a request's: no daemon heartbeat covers it, so no silence bound either.
				c.silence = 0
				r, err := collectWatch(c, id, strArg(a, "since"), time.Duration(wait*float64(time.Second))+time.Millisecond,
					150*time.Millisecond)
				if err != nil {
					return "", err
				}
				out, err := json.Marshal(r)
				return string(out), err
			})
		},
	}
}
