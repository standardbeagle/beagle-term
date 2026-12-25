package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
	"time"
)

// The daemon's event stream (docs/features/events.md): what happened to terminals, panes, messages,
// operations and desktops on one host, as it happens. The daemon decides what an event is, who it is
// about and whether a resume can be served; this file only subscribes, prints and long-polls.

const eventsUsage = `bctl events — what happens on this host's daemon, as it happens

  bctl events watch [--select S]... [--type T]... [--since <id>] [--count N] [--timeout <s>] [--json]
        Print events as they arrive. --since resumes after an id you saw (a gap is reported when
        the daemon no longer holds it, or restarted). Exit 0 after --count events, 124 on --timeout.
        Terminal states are looked at about once a second: a state that comes and goes between two
        looks makes no process.state event.
  bctl events query [--select S]... [--type T]... [--since <when>] [--until <when>] [--limit N] [--json]
        Events already past: the daemon's recent ring, then its event log for older windows.
        <when> is a duration ago (10m, 2h, 3d), an RFC 3339 time or unix milliseconds.
  bctl events emit <name> [--payload <json-object>]
        Raise a custom event (name: 1-64 of A-Z a-z 0-9 . _ : -, payload at most 4 KB). It is about your
        own terminal when run inside one.

  Selectors (any may match): *  process:<id>  pane:%N  sm:<sessionManagerId>  desktop:<id>
  Types (any may match): process.started process.state process.turnEnded process.notify process.badgeClicked process.exited
        process.programStatus
        message.received message.typed message.read operation.finished desktop.changed pane.opened pane.closed
        check.started check.updated check.finished server.shutdownPending server.shutdownCancelled
        server.shutdownProceeding custom,
        a prefix like process.*, or *
  All take --host wsl://[Distro] | ssh://[user@]host[:port] (or BEAGLE_HOST).`

// eventsConn is what watching needs: a call, and the notifications pushed on the same connection.
type eventsConn interface {
	Call(method string, params any) (json.RawMessage, error)
	NextNotification(timeout time.Duration) (Notification, error)
}

// beagleEvent is the part of an event the client reads; the rest is passed through as it came.
type beagleEvent struct {
	ID      string `json:"id"`
	At      int64  `json:"at"`
	Type    string `json:"type"`
	Subject struct {
		ProcessID string `json:"processId"`
		PaneID    string `json:"paneId"`
		DesktopID string `json:"desktopId"`
	} `json:"subject"`
	Data json.RawMessage `json:"data"`
}

// eventGap is the daemon saying a subscriber missed events: its sinceId was evicted or another
// daemon's (reason evicted-or-restarted), or its queue overflowed (overflow, with how many).
type eventGap struct {
	FromID string `json:"fromId,omitempty"`
	Reason string `json:"reason"`
	Lost   int64  `json:"lost,omitempty"`
}

func eventFilterParams(selectors, types []string) map[string]any {
	p := map[string]any{}
	if len(selectors) > 0 {
		p["selectors"] = selectors
	}
	if len(types) > 0 {
		p["types"] = types
	}
	return p
}

// subscribeEvents subscribes and returns the subscription id and whether the daemon already knows
// it cannot serve sinceId (a gap).
func subscribeEvents(c eventsConn, selectors, types []string, sinceID string) (string, bool, error) {
	params := eventFilterParams(selectors, types)
	if sinceID != "" {
		params["sinceId"] = sinceID
	}
	raw, err := c.Call("events.subscribe", params)
	if err != nil {
		return "", false, rpcMessage(err)
	}
	var r struct {
		SubscriptionID string `json:"subscriptionId"`
		Gap            bool   `json:"gap"`
	}
	if err := json.Unmarshal(raw, &r); err != nil {
		return "", false, err
	}
	return r.SubscriptionID, r.Gap, nil
}

func rpcMessage(err error) error {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		return errors.New(rpcErr.Message)
	}
	return err
}

// nextEvent reads the next event or gap of one subscription, skipping every other notification.
func nextEvent(c eventsConn, subID string, timeout time.Duration) (json.RawMessage, *eventGap, error) {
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
		var p struct {
			SubscriptionID string          `json:"subscriptionId"`
			Event          json.RawMessage `json:"event"`
		}
		if json.Unmarshal(n.Params, &p) != nil || p.SubscriptionID != subID {
			continue
		}
		switch n.Method {
		case "events.event":
			return p.Event, nil, nil
		case "events.gap":
			var g eventGap
			_ = json.Unmarshal(n.Params, &g)
			return nil, &g, nil
		}
	}
}

// eventBatch is one long-poll's answer: the MCP events_watch result.
type eventBatch struct {
	Events   []json.RawMessage `json:"events"`
	LastID   string            `json:"lastId,omitempty"`
	Gaps     []eventGap        `json:"gaps,omitempty"`
	TimedOut bool              `json:"timedOut,omitempty"`
}

// collectEvents long-polls: it waits up to wait for the first event, then takes whatever follows
// within settle, at most max. A caller passes LastID back as sinceID to miss nothing between polls.
func collectEvents(c eventsConn, selectors, types []string, sinceID string, wait, settle time.Duration, max int) (*eventBatch, error) {
	subID, gap, err := subscribeEvents(c, selectors, types, sinceID)
	if err != nil {
		return nil, err
	}
	b := &eventBatch{Events: []json.RawMessage{}, LastID: sinceID}
	if gap {
		b.Gaps = append(b.Gaps, eventGap{FromID: sinceID, Reason: "evicted-or-restarted"})
	}
	timeout := wait
	for len(b.Events) < max {
		ev, g, err := nextEvent(c, subID, timeout)
		if errors.Is(err, ErrWaitTimeout) {
			b.TimedOut = len(b.Events) == 0
			break
		}
		if err != nil {
			if len(b.Events) > 0 {
				break
			}
			return nil, err
		}
		if g != nil {
			if g.Reason != "evicted-or-restarted" || !gap {
				b.Gaps = append(b.Gaps, *g)
			}
			continue
		}
		b.Events = append(b.Events, ev)
		var e beagleEvent
		if json.Unmarshal(ev, &e) == nil && e.ID != "" {
			b.LastID = e.ID
		}
		timeout = settle
	}
	return b, nil
}

// parseWhen reads a --since/--until: a duration ago, an RFC 3339 time, or unix milliseconds.
func parseWhen(s string, now time.Time) (int64, error) {
	s = strings.TrimSpace(s)
	if ms, err := strconv.ParseInt(s, 10, 64); err == nil {
		return ms, nil
	}
	if strings.HasSuffix(s, "d") {
		if n, err := strconv.ParseFloat(strings.TrimSuffix(s, "d"), 64); err == nil && n >= 0 {
			return now.Add(-time.Duration(n * 24 * float64(time.Hour))).UnixMilli(), nil
		}
	}
	if d, err := time.ParseDuration(s); err == nil && d >= 0 {
		return now.Add(-d).UnixMilli(), nil
	}
	if t, err := time.Parse(time.RFC3339, s); err == nil {
		return t.UnixMilli(), nil
	}
	return 0, fmt.Errorf("not a time: %q (use 10m, 2h, 3d, an RFC 3339 time or unix ms)", s)
}

// eventLine is one event for a person: time, type, who, data.
func eventLine(raw json.RawMessage) string {
	var e beagleEvent
	if json.Unmarshal(raw, &e) != nil {
		return string(raw)
	}
	who := e.Subject.PaneID
	if e.Subject.ProcessID != "" {
		if who != "" {
			who += " "
		}
		who += e.Subject.ProcessID
	}
	if who == "" && e.Subject.DesktopID != "" {
		who = "desktop " + e.Subject.DesktopID
	}
	if who == "" {
		who = "-"
	}
	data := strings.TrimSpace(string(e.Data))
	if data == "null" {
		data = ""
	}
	if e.Type == "operation.finished" {
		var op operation
		if json.Unmarshal(e.Data, &op) == nil && op.State == stateCutOff {
			data += "  (the session server stopped while it ran; not run again)"
		}
	}
	return strings.TrimRight(fmt.Sprintf("%s  %-18s %-24s %s", userFormats().in(time.UnixMilli(e.At)).Format("15:04:05.000"), e.Type, who, data), " ")
}

func cmdEvents(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, eventsUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	os.Exit(runEvents(c, args[0], rest, os.Stdout, os.Stderr))
}

// runEvents is cmdEvents once connected, returning the exit status; the tests drive it.
func runEvents(c eventsConn, sub string, args []string, out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		fmt.Fprintf(errOut, "bctl: "+format+"\n", a...)
		return 1
	}
	asJSON := hasFlag(args, "--json")
	args = dropFlag(args, "--json")
	selectors, args := takeAllFlag(args, "--select")
	types, args := takeAllFlag(args, "--type")
	print := func(raw json.RawMessage) {
		if asJSON {
			fmt.Fprintln(out, string(raw))
		} else {
			fmt.Fprintln(out, eventLine(raw))
		}
	}

	switch sub {
	case "watch":
		since, args := takeStringFlag(args, "--since")
		countArg, args := takeStringFlag(args, "--count")
		timeoutArg, args := takeStringFlag(args, "--timeout")
		if len(args) > 0 {
			return fail("events watch: unexpected %q", args[0])
		}
		count := 0
		if countArg != "" {
			n, err := strconv.Atoi(countArg)
			if err != nil || n < 1 {
				return fail("--count wants a positive number")
			}
			count = n
		}
		var timeout time.Duration
		if timeoutArg != "" {
			s, err := strconv.ParseFloat(timeoutArg, 64)
			if err != nil || s <= 0 {
				return fail("--timeout wants seconds")
			}
			timeout = time.Duration(s * float64(time.Second))
		}
		subID, gap, err := subscribeEvents(c, selectors, types, since)
		if err != nil {
			return fail("%s", err)
		}
		if gap {
			fmt.Fprintf(errOut, "bctl: events since %s are no longer held (evicted, or the daemon restarted); watching from the oldest held\n", since)
		}
		deadline := time.Now().Add(timeout)
		for seen := 0; count == 0 || seen < count; {
			left := time.Duration(0)
			if timeout > 0 {
				if left = time.Until(deadline); left <= 0 {
					return exitTimedOut
				}
			}
			ev, g, err := nextEvent(c, subID, left)
			if errors.Is(err, ErrWaitTimeout) {
				return exitTimedOut
			}
			if err != nil {
				return fail("event stream ended: %s", err)
			}
			if g != nil {
				if g.Reason == "evicted-or-restarted" {
					continue // already said
				}
				fmt.Fprintf(errOut, "bctl: %d events were lost (%s) after %s\n", g.Lost, g.Reason, g.FromID)
				continue
			}
			print(ev)
			seen++
		}
		return 0

	case "query":
		sinceArg, args := takeStringFlag(args, "--since")
		untilArg, args := takeStringFlag(args, "--until")
		limitArg, args := takeStringFlag(args, "--limit")
		if len(args) > 0 {
			return fail("events query: unexpected %q", args[0])
		}
		params := eventFilterParams(selectors, types)
		now := time.Now()
		if sinceArg != "" {
			ms, err := parseWhen(sinceArg, now)
			if err != nil {
				return fail("--since: %s", err)
			}
			params["since"] = ms
		}
		if untilArg != "" {
			ms, err := parseWhen(untilArg, now)
			if err != nil {
				return fail("--until: %s", err)
			}
			params["until"] = ms
		}
		if limitArg != "" {
			n, err := strconv.Atoi(limitArg)
			if err != nil || n < 1 {
				return fail("--limit wants a positive number")
			}
			params["limit"] = n
		}
		raw, err := c.Call("events.query", params)
		if err != nil {
			return fail("%s", rpcMessage(err))
		}
		var r struct {
			Events []json.RawMessage `json:"events"`
		}
		if err := json.Unmarshal(raw, &r); err != nil {
			return fail("%s", err)
		}
		for _, e := range r.Events {
			print(e)
		}
		return 0

	case "emit":
		payloadArg, args := takeStringFlag(args, "--payload")
		if len(args) != 1 {
			return fail("usage: bctl events emit <name> [--payload <json-object>]")
		}
		params := map[string]any{"name": args[0]}
		if payloadArg != "" {
			var obj map[string]any
			if err := json.Unmarshal([]byte(payloadArg), &obj); err != nil || obj == nil {
				return fail("--payload must be a JSON object")
			}
			params["payload"] = json.RawMessage(payloadArg)
		}
		raw, err := c.Call("events.emit", params)
		if err != nil {
			return fail("%s", rpcMessage(err))
		}
		var r struct {
			ID string `json:"id"`
		}
		_ = json.Unmarshal(raw, &r)
		if asJSON {
			fmt.Fprintln(out, string(raw))
		} else {
			fmt.Fprintln(out, r.ID)
		}
		return 0
	}
	return fail("unknown events command %q (watch, query, emit)", sub)
}

func eventsMCPTools() []mcpTool {
	listProp := func(desc string) map[string]any {
		return map[string]any{"type": "array", "items": map[string]any{"type": "string"}, "description": desc}
	}
	return []mcpTool{
		{
			Name: "events_watch",
			Description: "Wait for things to happen on this host's BeagleTerm daemon instead of polling: a terminal started, " +
				"changed state (needs-input, working, idle), ended an agent turn, posted a notification or exited; a message " +
				"arrived; an operation finished; a desktop changed; a pane opened or closed; or a custom event. Long-polls: " +
				"returns as soon as events arrive (a short batch), or empty with timedOut after wait_seconds. Pass the lastId " +
				"it returns as since_id next time and nothing is missed between calls; gaps says when that was not possible. " +
				"Events are facts, never terminal output - read a screen with terminal_read. Use it instead of sleep-and-poll loops.",
			InputSchema: schema(map[string]map[string]any{
				"selectors":    listProp("Any of: \"*\", \"process:<id>\", \"pane:%N\", \"sm:<id>\", \"desktop:<id>\". Default: everything."),
				"types":        listProp("Any of the event types, or a prefix like \"process.*\". Default: every type."),
				"since_id":     str("The lastId of your previous call: replay what came after it first."),
				"wait_seconds": num("How long to wait for the first event (default 30, at most 300)."),
				"max_events":   num("At most this many events per call (default 50, at most 500)."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				wait := numArg(a, "wait_seconds", 30)
				if wait < 0 {
					wait = 0
				}
				if wait > 300 {
					wait = 300
				}
				max := int(numArg(a, "max_events", 50))
				if max < 1 {
					max = 1
				}
				if max > 500 {
					max = 500
				}
				return s.withClient(a, func(c *Client) (string, error) {
					// The wait is ours, not a request's: no daemon heartbeat covers it, so no silence bound either.
					c.silence = 0
					b, err := collectEvents(c, strListArg(a, "selectors"), strListArg(a, "types"), strArg(a, "since_id"),
						time.Duration(wait*float64(time.Second))+time.Millisecond, 250*time.Millisecond, max)
					if err != nil {
						return "", err
					}
					out, err := json.Marshal(b)
					return string(out), err
				})
			},
		},
		{
			Name: "events_emit",
			Description: "Raise a custom event on this host's daemon, for scripts and other agents watching with events_watch " +
				"(for example \"build.done\" with {\"ok\":true}). It is about your own terminal. name: 1-64 of A-Z a-z 0-9 . _ : -; " +
				"payload: a JSON object of at most 4 KB.",
			InputSchema: schema(map[string]map[string]any{
				"name":    str("The event name, e.g. build.done."),
				"payload": map[string]any{"type": "object", "description": "Optional data, a JSON object."},
			}, "name"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				name, err := requireStr(a, "name")
				if err != nil {
					return "", err
				}
				params := map[string]any{"name": name}
				if p, ok := a["payload"].(map[string]any); ok {
					params["payload"] = p
				}
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("events.emit", params)
					return string(r), rpcMessage(err)
				})
			},
		},
	}
}
