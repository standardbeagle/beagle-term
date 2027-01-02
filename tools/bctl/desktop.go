package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strconv"
	"strings"
)

func init() {
	declareTargets("desktop", map[string]int{"rename": 1, "close": 1, "attach": 1, "shutdown": 1, "move": 2,
		"dock": 1, "undock": 1, "pin": 1, "focus": 1, "split": 1, "save": 1})
}

// cmdDesktop implements `bctl desktop …`: the desktops (the window's tabs) a session-server daemon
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
//	shutdown <desktop>                    end a desktop and everything in it (this host's desktops; its terminals on other hosts through the window)
//	move <process> <desktop>              move a terminal to another desktop
//	dock <process> [--size N] [--column C]   put a terminal in the desktop's dock, in column C (an id,
//	                                      a 1-based position, or a type: preview|compact)
//	undock <process>                      put it back as a pane
//	pin <process> [--off] [--size N]      keep a terminal's size fixed (or stop)
//	focus <desktop|process>               bring it forward in the window (only switches tab if the window has focus)
//	split <process> [--beside <process>] [--down] [--off]   show a terminal beside another in the window
//	layouts [--path DIR]                  the desktop layouts a repository ships, and what each would start
//	save <desktop> [--name L] [--path DIR] [--replace]   save its arrangement to .beagleterm/<name>.layout.kdl
//	open <layout> [--path DIR] [--another]   make a desktop from one; an open one is shown instead of doubled
//
// A <desktop> is an id, a name (case-insensitive) or an id prefix of at least four characters; a
// <process> is a desktop process id, the daemon process id `term list` prints, a name, or a prefix.
// The daemon resolves every reference (desktop.resolve) over its own desktops and the ones other
// hosts own, together; two matches are an error naming each candidate and its host, never a guess.
func cmdDesktop(args []string) {
	if len(args) == 0 {
		fatal("desktop requires a subcommand\nUsage: bctl desktop list|new|rename|close|attach|shutdown|move|dock|undock|pin|focus|split|layouts|save|open [--host URI]")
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
		msg := describeDesktopError(rpcErr)
		fmt.Fprintf(os.Stderr, "bctl: %s\n", msg)
		if rpcErr.Reason() == "not-found" {
			os.Exit(exitNotFound)
		}
		os.Exit(exitStatusFor(msg))
	}
	var usage *desktopUsageError
	if errors.As(err, &usage) {
		fatal(usage.msg)
	}
	var nf *desktopNotFound
	if errors.As(err, &nf) {
		fmt.Fprintf(os.Stderr, "bctl: %s\n", nf.Error())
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
		Errors []string `json:"errors"` // of a layout file that did not open
	}
	_ = json.Unmarshal(e.Data, &d)
	for _, f := range d.Failures {
		msg += fmt.Sprintf("\n  %s (%s): %s", f.ID, f.Kind, f.Reason)
	}
	for _, line := range d.Errors {
		if !strings.Contains(msg, line) {
			msg += "\n  " + line
		}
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
	return fmt.Sprintf("no %s matches %q (see: bctl desktop list)", e.what, e.ref)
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

// refAnswer is the daemon's verdict on one reference (desktop.resolve). The daemon owns the rule
// (BeagleTerm.Layout.DesktopReference) and the scope — its own desktops and those the window told it
// other hosts own, together — so a name on two hosts is "ambiguous" with both candidates, never this
// host's first. The CLI used to resolve its own host's desktops first and fall back to the window,
// which silently picked the local one of two desktops the window called ambiguous.
type refAnswer struct {
	Match      string         `json:"match"` // one | none | ambiguous
	ID         string         `json:"id"`
	Name       string         `json:"name"`
	DesktopID  string         `json:"desktopId"`
	Owner      string         `json:"owner"`
	Local      bool           `json:"local"`
	Candidates []refCandidate `json:"candidates"`
}

type refCandidate struct {
	ID          string `json:"id"`
	Name        string `json:"name"`
	DesktopName string `json:"desktopName"`
	Owner       string `json:"owner"`
	Local       bool   `json:"local"`
}

func (a *refAnswer) one() bool       { return a != nil && a.Match == "one" }
func (a *refAnswer) ambiguous() bool { return a != nil && a.Match == "ambiguous" }
func (a *refAnswer) localOne() bool  { return a.one() && a.Local }

// idOr is the resolved id when the reference named exactly one, else the reference as typed (the
// window may know a host this daemon was never told about, and resolves it by the same rule).
func (a *refAnswer) idOr(ref string) string {
	if a.one() {
		return a.ID
	}
	return ref
}

// ownerLabel is how a candidate's host is printed: the daemon's label, or "this host".
func ownerLabel(owner string, local bool) string {
	if local || owner == "" {
		return "this host"
	}
	return owner
}

type resolveReply struct {
	Desktop *refAnswer `json:"desktop"`
	Process *refAnswer `json:"process"`
}

// resolveRefs asks the daemon what the references name. An empty reference is not sent.
func resolveRefs(c *Client, desktopRef, processRef string) (*resolveReply, error) {
	p := map[string]any{}
	if desktopRef != "" {
		p["desktop"] = desktopRef
	}
	if processRef != "" {
		p["process"] = processRef
	}
	raw, err := c.Call("desktop.resolve", p)
	if err != nil {
		var rpcErr *RPCError
		if errors.As(err, &rpcErr) && rpcErr.Code == -32601 {
			return nil, usagef("this host's session server is too old to resolve desktop references; reconnect from the window to update it")
		}
		return nil, err
	}
	var r resolveReply
	if err := json.Unmarshal(raw, &r); err != nil {
		return nil, fmt.Errorf("unexpected desktop.resolve reply: %w", err)
	}
	return &r, nil
}

// ambiguousRef names every candidate the daemon found, with its host, so the user can pick an id.
func ambiguousRef(what, ref string, a *refAnswer) error {
	var b strings.Builder
	fmt.Fprintf(&b, "more than one %s matches %q; use its id:", what, ref)
	for _, c := range a.Candidates {
		where := ownerLabel(c.Owner, c.Local)
		if c.DesktopName != "" {
			where = c.DesktopName + " on " + where
		}
		fmt.Fprintf(&b, "\n  %s  %s  (%s)", c.ID, c.Name, where)
	}
	return usagef("%s", b.String())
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
			return nil, usagef("usage: bctl desktop %s", usage)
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
		r, err := resolveRefs(c, pos[0], "")
		if err != nil {
			return nil, err
		}
		d := r.Desktop
		switch {
		case d.ambiguous():
			return nil, ambiguousRef("desktop", pos[0], d)
		case d.localOne():
			params["id"] = d.ID
			return c.Call(method, params)
		}
		if sub == "shutdown" {
			// Ending another host's work from here is not forwarded: it must stop that work first.
			if d.one() {
				return nil, usagef("%q is a desktop on %s; shut it down from its own host or the window", pos[0], ownerLabel(d.Owner, false))
			}
			return nil, &desktopNotFound{"desktop", pos[0]}
		}
		return forward(c, method, params, d.idOr(pos[0]), "")

	case "move":
		pos, err := positional(2, "move <process> <desktop>")
		if err != nil {
			return nil, err
		}
		r, err := resolveRefs(c, pos[1], pos[0])
		if err != nil {
			return nil, err
		}
		if r.Process.ambiguous() {
			return nil, ambiguousRef("process", pos[0], r.Process)
		}
		if r.Desktop.ambiguous() {
			return nil, ambiguousRef("desktop", pos[1], r.Desktop)
		}
		if r.Process.localOne() && r.Desktop.localOne() {
			return c.Call("desktop.moveProcess", map[string]any{"processId": r.Process.ID, "toDesktopId": r.Desktop.ID})
		}
		return forward(c, "desktop.moveProcess", map[string]any{}, r.Desktop.idOr(pos[1]), r.Process.idOr(pos[0]))

	case "dock", "undock", "pin":
		pos, err := positional(1, sub+" <process>")
		if err != nil {
			return nil, err
		}
		size, rest, err := takeIntFlag(args, "--size")
		if err != nil {
			return nil, err
		}
		column, rest := takeStringFlag(rest, "--column")
		if column != "" && sub != "dock" {
			return nil, usagef("--column is for dock")
		}
		params := map[string]any{}
		switch sub {
		case "dock":
			params["placement"] = "drawer"
			if column != "" {
				params["column"] = column
			}
		case "undock":
			params["placement"] = "pane"
		case "pin":
			params["pinned"] = !hasFlag(rest, "--off")
		}
		if size != nil {
			params["size"] = *size
		}
		r, err := resolveRefs(c, "", pos[0])
		if err != nil {
			return nil, err
		}
		switch p := r.Process; {
		case p.ambiguous():
			return nil, ambiguousRef("process", pos[0], p)
		case p.localOne():
			params["processId"] = p.ID
			return c.Call("desktop.setPlacement", params)
		}
		return forward(c, "desktop.setPlacement", params, "", r.Process.idOr(pos[0]))

	case "focus":
		pos, err := positional(1, "focus <desktop|process>")
		if err != nil {
			return nil, err
		}
		// The daemon says what the reference names (a desktop first, then a process); the window
		// resolves an id, or a reference no host told this daemon about, by the same rule.
		if hasFlag(args, "--process") {
			r, err := resolveRefs(c, "", pos[0])
			if err != nil {
				return nil, err
			}
			if r.Process.ambiguous() {
				return nil, ambiguousRef("process", pos[0], r.Process)
			}
			return c.Call("desktop.focus", map[string]any{"process": r.Process.idOr(pos[0])})
		}
		r, err := resolveRefs(c, pos[0], pos[0])
		if err != nil {
			return nil, err
		}
		switch {
		case r.Desktop.one():
			return c.Call("desktop.focus", map[string]any{"desktop": r.Desktop.ID})
		case r.Desktop.ambiguous():
			return nil, ambiguousRef("desktop", pos[0], r.Desktop)
		case r.Process.one():
			return c.Call("desktop.focus", map[string]any{"process": r.Process.ID})
		case r.Process.ambiguous():
			return nil, ambiguousRef("process", pos[0], r.Process)
		}
		return c.Call("desktop.focus", map[string]any{"desktop": pos[0]})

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

	case "layouts", "save", "open":
		return desktopLayout(c, sub, args)

	default:
		return nil, usagef("unknown desktop subcommand %q (list|new|rename|close|attach|shutdown|move|dock|undock|pin|focus|split|layouts|save|open)", sub)
	}
}
