package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strconv"
	"strings"
)

// The browser panel verbs. One table drives both `beaglectl browser <verb>` and the MCP `ui` tool's
// browser domain, so the two cannot drift. A verb is a command to a panel inside the running BeagleTerm window,
// sent over the GUI control socket (not the daemon: the panels live in the window).
type browserVerb struct {
	name    string
	desc    string
	primary string   // the field a bare CLI argument fills
	fields  []string // fields the verb accepts, from browserFields
	require []string
	panel   bool // takes a panel id (otherwise it acts on the newest panel / on the window)
	ro      bool
}

var browserFields = map[string]map[string]any{
	"url":        str("Address to show. Only http and https."),
	"ref":        str("Element ref from a snapshot (preferred over a selector)."),
	"selector":   str("CSS selector, when there is no ref."),
	"text":       str("Text to type, or text to wait for."),
	"value":      str("Option value to choose."),
	"key":        str("Key to press, e.g. Enter, Tab, Escape."),
	"expression": str("JavaScript expression to evaluate in the page; the result is returned as JSON."),
	"to":         str("Scroll target: top or bottom."),
	"level":      str("Only console entries of this level (log, info, warn, error)."),
	"submit":     flag("Press Enter after typing."),
	"append":     flag("Add to the field's content instead of replacing it."),
	"clear":      flag("Empty the buffer after reading it."),
	"reuse":      flag("open only, and the default: a panel this terminal (or another terminal in its project) opened for the same site takes the page instead of a second panel. The session server decides which panel."),
	"new":        flag("open only: always open another panel, even if one already shows this site for your project."),
	"as":         str("How to show the panel: modal (a large overlay over the desktop), tile (a pane beside what is in front), dock (a card in the dock drawer) or front (the desktop's foreground)."),
	"x":          num("Horizontal scroll distance in pixels."),
	"y":          num("Vertical scroll distance in pixels."),
	"limit":      num("Most recent entries to return (default 100)."),
	"timeoutMs":  num("How long to wait, in milliseconds."),
}

var browserVerbs = []browserVerb{
	{name: "open", desc: "Open a web page in a browser panel on your terminal's desktop (else the active one), whatever the window's open-pages setting says. A localhost port of your host (WSL, SSH) is forwarded first. Lands beside your terminal. Opening the same site again from your terminal or project navigates the panel it opened before (reused true) instead of adding one; new: true always opens another. Returns {panelId, url (what the panel loaded, after any forward), originalUrl, reused, forwarded, desktopId, notes}. Localhost dev servers work, including hot reload.", primary: "url", fields: []string{"url", "reuse", "new"}, require: []string{"url"}},
	{name: "list", desc: "List the open browser panels with their address and title.", ro: true},
	{name: "navigate", desc: "Load another address in a panel, by panel id (e.g. a dev server that restarted on a new port). Forwarded like open; returns the same fields as open, with reused true.", primary: "url", fields: []string{"url"}, require: []string{"url"}, panel: true},
	{name: "close", desc: "Close a browser panel.", panel: true},
	{name: "present", desc: "Show a panel as a modal over its desktop, as a tile beside what is in front, in the dock drawer, or in front. The panel keeps its page (and stays drivable) in every one.", primary: "as", fields: []string{"as"}, require: []string{"as"}, panel: true},
	{name: "snapshot", desc: "Read the page as a compact outline of interactive elements, each with a ref you can pass to click, type or select. Call it again after the page changes.", panel: true, ro: true},
	{name: "click", desc: "Click an element.", primary: "ref", fields: []string{"ref", "selector"}, panel: true},
	{name: "type", desc: "Type into an input, textarea or contenteditable element.", primary: "text", fields: []string{"ref", "selector", "text", "submit", "append"}, require: []string{"text"}, panel: true},
	{name: "select", desc: "Choose an option in a <select>.", primary: "value", fields: []string{"ref", "selector", "value"}, require: []string{"value"}, panel: true},
	{name: "press", desc: "Press a key in the focused element.", primary: "key", fields: []string{"key"}, require: []string{"key"}, panel: true},
	{name: "eval", desc: "Evaluate a JavaScript expression in the page and return its value.", primary: "expression", fields: []string{"expression"}, require: []string{"expression"}, panel: true},
	{name: "text", desc: "Visible text of the page, or of one element.", fields: []string{"ref", "selector"}, panel: true, ro: true},
	{name: "html", desc: "HTML of the page, or of one element.", fields: []string{"ref", "selector"}, panel: true, ro: true},
	{name: "scroll", desc: "Scroll the page, or bring an element into view.", fields: []string{"ref", "selector", "to", "x", "y"}, panel: true},
	{name: "console", desc: "Console output and uncaught errors the page has produced since it loaded.", fields: []string{"level", "limit", "clear"}, panel: true, ro: true},
	{name: "network", desc: "Network requests the page has made (fetch and XHR), with status and timing.", fields: []string{"limit", "clear"}, panel: true, ro: true},
	{name: "wait_for", desc: "Wait until a selector exists or text appears on the page.", fields: []string{"selector", "text", "timeoutMs"}, panel: true, ro: true},
	{name: "back", desc: "Go back in the panel's history.", panel: true},
	{name: "forward", desc: "Go forward in the panel's history.", panel: true},
	{name: "reload", desc: "Reload the page.", panel: true},
	{name: "info", desc: "Address, title, load state, viewport and scroll position of the page.", panel: true, ro: true},
}

func findBrowserVerb(name string) *browserVerb {
	name = strings.ReplaceAll(name, "-", "_")
	for i := range browserVerbs {
		if browserVerbs[i].name == name {
			return &browserVerbs[i]
		}
	}
	return nil
}

// browserCall sends one verb to the window and returns the page's JSON answer. It asks this host's
// daemon first (window.call {domain:"browser"}), which reaches the window from a WSL or SSH host too,
// and falls back to the window's control socket when the daemon could not hand the verb to a window
// (unreachable, too old to know window.call, or no window subscribed to it) — so nothing that worked
// on the window's own machine before stops working.
func browserCall(verb string, panelID string, args map[string]any) (json.RawMessage, error) {
	args = openReuseArgs(verb, args)
	reply, err := browserCallDaemon(verb, panelID, args)
	if err == nil || !browserFallsBack(err) {
		return reply, err
	}
	reply, cerr := browserCallControl(verb, panelID, args)
	var daemonSaid, controlSaid *RPCError
	if cerr != nil && errors.As(err, &daemonSaid) && !errors.As(cerr, &controlSaid) {
		// No control socket here (a WSL/SSH host): the daemon's reason ("no-window") is the useful one.
		return nil, err
	}
	return reply, cerr
}

// openReuseArgs turns `open --new` into the session server's reuse:false; the session server decides the
// rest (BrowserPanelReuse). Other verbs are returned as they are.
func openReuseArgs(verb string, args map[string]any) map[string]any {
	if verb != "open" {
		return args
	}
	if fresh, ok := args["new"].(bool); ok {
		out := map[string]any{}
		for k, v := range args {
			if k != "new" {
				out[k] = v
			}
		}
		if fresh {
			out["reuse"] = false
		}
		return out
	}
	return args
}

func browserCallDaemon(verb string, panelID string, args map[string]any) (json.RawMessage, error) {
	c, err := ConnectDaemon()
	if err != nil {
		return nil, err
	}
	defer c.Close()
	wargs := map[string]any{}
	for k, v := range args {
		wargs[k] = v
	}
	if panelID != "" {
		wargs["panelId"] = panelID
	}
	timeout := 0.0
	if t, ok := args["timeoutMs"].(float64); ok && t > 0 {
		timeout = t + 5000
	}
	return windowCall(c, "browser", verb, wargs, timeout)
}

// browserFallsBack: the daemon never reached a window, so the control socket may still. A refusal a
// window gave (timeout, not-found, invalid …) is its answer and is not retried elsewhere.
func browserFallsBack(err error) bool {
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		return true // no daemon, or the connection broke
	}
	return rpcErr.Code == -32601 || rpcErr.Reason() == "no-window"
}

// browserCallControl is the window's own control socket: only on the machine the window runs on.
func browserCallControl(verb string, panelID string, args map[string]any) (json.RawMessage, error) {
	client, err := ConnectAndAuth()
	if err != nil {
		// On a WSL or SSH host there is no window control socket: the window is on another machine.
		// Opening a panel still works through this host's daemon, which hands the address to the window
		// holding this terminal (and the window forwards a localhost port first). The other verbs drive
		// a panel's page and need the socket.
		if address, ok := args["url"].(string); ok && verb == "open" {
			if reply, derr := daemonOpenURL(address, openPanel); derr == nil {
				return reply, nil
			}
		}
		return nil, err
	}
	defer client.Close()
	params := map[string]any{"cmd": verb, "args": args}
	if panelID != "" {
		params["panelId"] = panelID
	}
	if t, ok := args["timeoutMs"].(float64); ok && t > 0 {
		params["timeoutMs"] = int(t) + 5000
	}
	return client.Call("browser", params)
}

// browserArgs keeps the verb's own fields from a, checks what it requires, and returns the panel id.
// The MCP `ui` tool validates browser verbs through it.
func browserArgs(v *browserVerb, a map[string]any) (map[string]any, string, error) {
	args := map[string]any{}
	accepted := map[string]bool{"panel": true, "panelId": true}
	for _, f := range v.fields {
		accepted[f] = true
		if val, ok := a[f]; ok {
			args[f] = val
		}
	}
	var unknown []string
	for k := range a {
		if !accepted[k] {
			unknown = append(unknown, k)
		}
	}
	if len(unknown) > 0 {
		return nil, "", unknownArgsError("browser "+v.name, unknown, append(append([]string{}, v.fields...), "panel"))
	}
	for _, r := range v.require {
		if _, ok := args[r]; !ok {
			return nil, "", fmt.Errorf("browser %s needs %s", v.name, r)
		}
	}
	// click needs a target; scroll may use to/x/y instead.
	if v.name == "click" && strArg(args, "ref") == "" && strArg(args, "selector") == "" {
		return nil, "", fmt.Errorf("browser click needs ref or selector")
	}
	if err := checkTargetIDs(a, []string{"panel", "panelId"}); err != nil { // blank would drive the newest panel
		return nil, "", err
	}
	panel := strArg(a, "panel")
	if panel == "" {
		panel = strArg(a, "panelId")
	}
	return args, panel, nil
}

func init() {
	declareTargets("browser", map[string]int{"open": 1, "navigate": 1, "click": 1}, "--panel") // left out: the newest panel
}

// cmdBrowser implements `beaglectl browser <verb> [value] [--field value …] [--panel id] [--pretty]`.
//
//	beaglectl browser open http://localhost:5173
//	beaglectl browser snapshot
//	beaglectl browser click e7
//	beaglectl browser type "hello" --ref e3 --submit
//	beaglectl browser console --level error --limit 20
func cmdBrowser(args []string) {
	if len(args) == 0 || args[0] == "help" || args[0] == "--help" {
		names := make([]string, len(browserVerbs))
		for i, v := range browserVerbs {
			names[i] = v.name
		}
		fatal("browser requires a verb\nUsage: beaglectl browser <" + strings.Join(names, "|") + "|watch> [value] [--field value] [--panel id]\n" +
			"       beaglectl browser watch [--panel id] [--json] [--types console,errors,network,nav] [--bodies] [--count N] [--timeout s]")
	}
	if args[0] == "watch" {
		os.Exit(cmdBrowserWatch(args[1:]))
	}
	v := findBrowserVerb(args[0])
	if v == nil {
		fatal(fmt.Sprintf("unknown browser verb %q (see beaglectl browser help)", args[0]))
	}
	rest, pretty, _ := parseFlagsAndArgs(args[1:])
	panelID := ""
	fields := map[string]bool{}
	for _, f := range v.fields {
		fields[f] = true
	}
	out := map[string]any{}
	var positional []string
	for i := 0; i < len(rest); i++ {
		a := rest[i]
		if !strings.HasPrefix(a, "--") {
			positional = append(positional, a)
			continue
		}
		name := strings.TrimPrefix(a, "--")
		if name == "json" {
			continue
		}
		if name == "panel" {
			if i+1 >= len(rest) {
				fatal("--panel needs a panel id")
			}
			i++
			panelID = rest[i]
			continue
		}
		if name == "timeout" { // seconds, to match the other beaglectl commands
			name = "timeoutMs"
			if i+1 >= len(rest) {
				fatal("--timeout needs seconds")
			}
			i++
			secs, err := strconv.ParseFloat(rest[i], 64)
			if err != nil {
				fatal("--timeout needs seconds")
			}
			out["timeoutMs"] = secs * 1000
			continue
		}
		if !fields[name] {
			fatal(fmt.Sprintf("browser %s does not take --%s", v.name, name))
		}
		if browserFields[name]["type"] == "boolean" {
			out[name] = true
			continue
		}
		if i+1 >= len(rest) {
			fatal(fmt.Sprintf("--%s needs a value", name))
		}
		i++
		if browserFields[name]["type"] == "number" {
			n, err := strconv.ParseFloat(rest[i], 64)
			if err != nil {
				fatal(fmt.Sprintf("--%s needs a number", name))
			}
			out[name] = n
		} else {
			out[name] = rest[i]
		}
	}
	if len(positional) > 0 {
		if v.primary == "" {
			fatal(fmt.Sprintf("browser %s takes no argument", v.name))
		}
		out[v.primary] = strings.Join(positional, " ")
		// A bare id for click/type targets is a ref; a CSS selector is recognisable by its punctuation.
		if v.primary == "ref" && strings.ContainsAny(positional[0], ".#[ >:") {
			out["selector"] = out["ref"]
			delete(out, "ref")
		}
	}
	for _, r := range v.require {
		if _, ok := out[r]; !ok {
			fatal(fmt.Sprintf("browser %s needs %s", v.name, r))
		}
	}
	if v.name == "click" && out["ref"] == nil && out["selector"] == nil {
		fatal("browser click needs a ref or --selector")
	}
	reply, err := browserCall(v.name, panelID, out)
	if err != nil {
		msg, code := describeWindowError(err)
		fmt.Fprintf(os.Stderr, "beaglectl: %s\n", msg)
		os.Exit(code)
	}
	outputJSON(json.RawMessage(reply), pretty)
}
