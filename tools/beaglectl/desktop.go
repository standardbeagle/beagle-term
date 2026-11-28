package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strconv"
	"strings"
)

// cmdDesktop implements `beaglectl desktop …`: the desktops (the window's tabs) a session-server daemon
// owns, edited from any host's terminal. A desktop belongs to the daemon it was made on, so these talk
// to THIS host's daemon (or --host's); an edit naming a desktop another host owns is passed through the
// open BeagleTerm window, which reaches every host. Every edit reaches every open window at once
// (desktop.changed), so a `desktop new` on an SSH host puts a tab in the window.
//
//	list                                  this host's desktops, plus those the window says other hosts own
//	new <name…>                           a new desktop on this host
//	rename <desktop> <name…>              rename a desktop
//	close <desktop>                       stop showing it as a tab; its work keeps running (attach brings it back)
//	attach <desktop>                      show a closed desktop as a tab again
//	shutdown <desktop>                    end a desktop and everything in it (this host's desktops only)
//	move <process> <desktop>              move a terminal to another desktop
//	dock <process> [--size N]             put a terminal in the desktop's drawer
//	undock <process>                      put it back as a pane
//	pin <process> [--off] [--size N]      keep a terminal's size fixed (or stop)
//	focus <desktop|process>               bring it forward in the window (only switches tab if the window has focus)
//	split <process> [--beside <process>] [--down] [--off]   show a terminal beside another in the window
//
// A <desktop> is an id, a name (case-insensitive) or an id prefix of at least four characters; a
// <process> is a desktop process id, the daemon process id `term list` prints, a name, or a prefix.
// Two matches are an error, never a guess.
func cmdDesktop(args []string) {
	if len(args) == 0 {
		fatal("desktop requires a subcommand\nUsage: beaglectl desktop list|new|rename|close|attach|shutdown|move|dock|undock|pin|focus|split [--host URI]")
	}
	host, rest := takeHostFlag(args[1:])
	remaining, pretty, _ := parseFlagsAndArgs(rest)
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	result, err := desktopRun(client, args[0], remaining)
	if err != nil {
		desktopFatal(err)
	}
	outputJSON(json.RawMessage(result), pretty)
}

// desktopFatal prints a daemon refusal with the owner it named, and exits 125 for "not found".
func desktopFatal(err error) {
	var rpcErr *RPCError
	if errors.As(err, &rpcErr) {
		fmt.Fprintf(os.Stderr, "beaglectl: %s\n", describeDesktopError(rpcErr))
		if rpcErr.Reason() == "not-found" {
			os.Exit(exitNotFound)
		}
		os.Exit(1)
	}
	var usage *desktopUsageError
	if errors.As(err, &usage) {
		fatal(usage.msg)
	}
	var nf *desktopNotFound
	if errors.As(err, &nf) {
		fmt.Fprintf(os.Stderr, "beaglectl: %s\n", nf.Error())
		os.Exit(exitNotFound)
	}
	fatal(err.Error())
}

// describeDesktopError is the daemon's refusal as it said it: the message, the owner it named, and,
// for a shutdown that kept the desktop, each record it could not end and why. No verdict of its own.
func describeDesktopError(e *RPCError) string {
	msg := e.Message
	if owner := e.dataString("owner"); owner != "" {
		msg += " (owned by " + owner + ")"
	}
	var d struct {
		Failures []struct {
			ID     string `json:"id"`
			Kind   string `json:"kind"`
			Reason string `json:"reason"`
		} `json:"failures"`
	}
	_ = json.Unmarshal(e.Data, &d)
	for _, f := range d.Failures {
		msg += fmt.Sprintf("\n  %s (%s): %s", f.ID, f.Kind, f.Reason)
	}
	return msg
}

func (e *RPCError) dataString(key string) string {
	var d map[string]any
	_ = json.Unmarshal(e.Data, &d)
	s, _ := d[key].(string)
	return s
}

type desktopUsageError struct{ msg string }

func (e *desktopUsageError) Error() string { return e.msg }

type desktopNotFound struct{ what, ref string }

func (e *desktopNotFound) Error() string {
	return fmt.Sprintf("no %s matches %q (see: beaglectl desktop list)", e.what, e.ref)
}

func usagef(format string, a ...any) error { return &desktopUsageError{fmt.Sprintf(format, a...)} }

// desktopListing is the part of desktop.list a reference is resolved against.
type desktopListing struct {
	DaemonInstanceID string           `json:"daemonInstanceId"`
	Rev              int64            `json:"rev"`
	Desktops         []listedDesktop  `json:"desktops"`
	Elsewhere        []elsewhereEntry `json:"elsewhere"`
}

type listedDesktop struct {
	ID         string          `json:"id"`
	Name       string          `json:"name"`
	DetachedAt *string         `json:"detachedAt"`
	Processes  []listedProcess `json:"processes"`
}

type listedProcess struct {
	ID              string `json:"id"`
	Name            string `json:"name"`
	DaemonProcessID string `json:"daemonProcessId"`
}

type elsewhereEntry struct {
	ID        string          `json:"id"`
	Name      string          `json:"name"`
	Owner     string          `json:"owner"`
	Detached  bool            `json:"detached"`
	Processes []listedProcess `json:"processes"`
}

type match int

const (
	matchNone match = iota
	matchOne
	matchMany
)

// resolveRef finds the one item a reference names: exact id (or alternate id), then a unique
// case-insensitive name, then a unique id prefix of at least four characters. It mirrors the
// window's resolver (DaemonDesktopBackend.Resolve), so a forwarded reference means the same thing.
func resolveRef[T any](items []T, ref string, id func(T) string, name func(T) string, alt func(T) string) (match, int) {
	pick := func(hits []int) (match, int) {
		switch len(hits) {
		case 0:
			return matchNone, -1
		case 1:
			return matchOne, hits[0]
		default:
			return matchMany, -1
		}
	}
	var exact, named, prefixed []int
	for i, it := range items {
		if id(it) == ref || (alt != nil && alt(it) != "" && alt(it) == ref) {
			exact = append(exact, i)
		}
	}
	if len(exact) > 0 {
		return pick(exact)
	}
	for i, it := range items {
		if strings.EqualFold(name(it), ref) {
			named = append(named, i)
		}
	}
	if len(named) > 0 {
		return pick(named)
	}
	if len(ref) < 4 {
		return matchNone, -1
	}
	for i, it := range items {
		if strings.HasPrefix(id(it), ref) {
			prefixed = append(prefixed, i)
		}
	}
	return pick(prefixed)
}

type localProcess struct {
	Desktop string
	listedProcess
}

func (l *desktopListing) desktop(ref string) (match, *listedDesktop) {
	m, i := resolveRef(l.Desktops, ref, func(d listedDesktop) string { return d.ID }, func(d listedDesktop) string { return d.Name }, nil)
	if m != matchOne {
		return m, nil
	}
	return m, &l.Desktops[i]
}

func (l *desktopListing) process(ref string) (match, *localProcess) {
	var all []localProcess
	for _, d := range l.Desktops {
		for _, p := range d.Processes {
			all = append(all, localProcess{d.ID, p})
		}
	}
	m, i := resolveRef(all, ref, func(p localProcess) string { return p.ID }, func(p localProcess) string { return p.Name },
		func(p localProcess) string { return p.DaemonProcessID })
	if m != matchOne {
		return m, nil
	}
	return m, &all[i]
}

func listDesktops(c *Client) (*desktopListing, json.RawMessage, error) {
	raw, err := c.Call("desktop.list", map[string]any{})
	if err != nil {
		return nil, nil, err
	}
	var l desktopListing
	if err := json.Unmarshal(raw, &l); err != nil {
		return nil, nil, fmt.Errorf("unexpected desktop.list reply: %w", err)
	}
	return &l, raw, nil
}

// forward asks the window to make an edit this host's daemon cannot (the desktop is another host's).
func forward(c *Client, method string, params map[string]any, desktopRef, processRef string) (json.RawMessage, error) {
	p := map[string]any{"method": method, "params": params}
	if desktopRef != "" {
		p["desktop"] = desktopRef
	}
	if processRef != "" {
		p["process"] = processRef
	}
	return c.Call("desktop.forward", p)
}

func ambiguous(what, ref string) error {
	return usagef("more than one %s matches %q; use its id (see: beaglectl desktop list)", what, ref)
}

func takeIntFlag(args []string, name string) (*int, []string, error) {
	v, rest := takeStringFlag(args, name)
	if v == "" {
		return nil, rest, nil
	}
	n, err := strconv.Atoi(v)
	if err != nil {
		return nil, rest, usagef("%s must be a number", name)
	}
	return &n, rest, nil
}

// desktopRun performs one verb and returns the daemon's reply. Shared by the CLI and the MCP tools.
func desktopRun(c *Client, sub string, args []string) (json.RawMessage, error) {
	positional := func(n int, usage string) ([]string, error) {
		var pos []string
		for _, a := range args {
			if !strings.HasPrefix(a, "--") {
				pos = append(pos, a)
			}
		}
		if len(pos) < n {
			return nil, usagef("usage: beaglectl desktop %s", usage)
		}
		return pos, nil
	}

	switch sub {
	case "list":
		_, raw, err := listDesktops(c)
		return raw, err

	case "new":
		pos, err := positional(1, "new <name…>")
		if err != nil {
			return nil, err
		}
		return c.Call("desktop.create", map[string]any{"name": strings.Join(pos, " ")})

	case "rename", "close", "attach", "shutdown":
		usage := map[string]string{"rename": "rename <desktop> <name…>", "close": "close <desktop>",
			"attach": "attach <desktop>", "shutdown": "shutdown <desktop>"}[sub]
		need := 1
		if sub == "rename" {
			need = 2
		}
		pos, err := positional(need, usage)
		if err != nil {
			return nil, err
		}
		method := map[string]string{"rename": "desktop.rename", "close": "desktop.detach",
			"attach": "desktop.reattach", "shutdown": "desktop.shutdown"}[sub]
		params := map[string]any{}
		if sub == "rename" {
			params["name"] = strings.Join(pos[1:], " ")
		}
		l, _, err := listDesktops(c)
		if err != nil {
			return nil, err
		}
		switch m, d := l.desktop(pos[0]); m {
		case matchOne:
			params["id"] = d.ID
			return c.Call(method, params)
		case matchMany:
			return nil, ambiguous("desktop", pos[0])
		}
		if sub == "shutdown" {
			// Ending another host's work from here is not forwarded: it must stop that work first.
			return nil, usagef("%q is not a desktop on this host; shut it down from its own host or the window", pos[0])
		}
		return forward(c, method, params, pos[0], "")

	case "move":
		pos, err := positional(2, "move <process> <desktop>")
		if err != nil {
			return nil, err
		}
		l, _, err := listDesktops(c)
		if err != nil {
			return nil, err
		}
		pm, p := l.process(pos[0])
		dm, d := l.desktop(pos[1])
		if pm == matchMany {
			return nil, ambiguous("process", pos[0])
		}
		if dm == matchMany {
			return nil, ambiguous("desktop", pos[1])
		}
		if pm == matchOne && dm == matchOne {
			return c.Call("desktop.moveProcess", map[string]any{"processId": p.ID, "toDesktopId": d.ID})
		}
		return forward(c, "desktop.moveProcess", map[string]any{}, pos[1], pos[0])

	case "dock", "undock", "pin":
		pos, err := positional(1, sub+" <process>")
		if err != nil {
			return nil, err
		}
		size, rest, err := takeIntFlag(args, "--size")
		if err != nil {
			return nil, err
		}
		params := map[string]any{}
		switch sub {
		case "dock":
			params["placement"] = "drawer"
		case "undock":
			params["placement"] = "pane"
		case "pin":
			params["pinned"] = !hasFlag(rest, "--off")
		}
		if size != nil {
			params["size"] = *size
		}
		l, _, err := listDesktops(c)
		if err != nil {
			return nil, err
		}
		switch m, p := l.process(pos[0]); m {
		case matchOne:
			params["processId"] = p.ID
			return c.Call("desktop.setPlacement", params)
		case matchMany:
			return nil, ambiguous("process", pos[0])
		}
		return forward(c, "desktop.setPlacement", params, "", pos[0])

	case "focus":
		pos, err := positional(1, "focus <desktop|process>")
		if err != nil {
			return nil, err
		}
		// The window resolves the reference; say which kind it is when this host can tell.
		params := map[string]any{"desktop": pos[0]}
		if l, _, err := listDesktops(c); err == nil {
			if m, _ := l.desktop(pos[0]); m != matchOne {
				if pm, p := l.process(pos[0]); pm == matchOne {
					params = map[string]any{"process": p.ID}
				}
			}
		}
		if hasFlag(args, "--process") {
			params = map[string]any{"process": pos[0]}
		}
		return c.Call("desktop.focus", params)

	case "split":
		beside, rest := takeStringFlag(args, "--beside")
		args = rest
		pos, err := positional(1, "split <process> [--beside <process>] [--down] [--off]")
		if err != nil {
			return nil, err
		}
		params := map[string]any{"process": pos[0], "dir": "right"}
		if hasFlag(args, "--down") {
			params["dir"] = "down"
		}
		if hasFlag(args, "--off") {
			params["off"] = true
		}
		if beside != "" {
			params["beside"] = beside
		}
		return c.Call("desktop.split", params)

	default:
		return nil, usagef("unknown desktop subcommand %q (list|new|rename|close|attach|shutdown|move|dock|undock|pin|focus|split)", sub)
	}
}
