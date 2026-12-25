package main

import (
	"bytes"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

// The window verbs: what the BeagleTerm window shows over and beside a desktop — editors, viewers,
// widget panels, agent chats, the dock — driven from any host's terminal. One table drives both
// `bctl <domain> <verb>` and the MCP `ui` tool (ui.go), so the two cannot drift.
//
// Every verb is one daemon RPC, `window.call {domain, cmd, args}`: THIS host's daemon hands it to the
// window holding the caller's terminal (or the newest window) and relays the window's answer. That is
// what makes them work from a WSL or SSH host, where there is no window control socket. The daemon
// learns which terminal is asking from BEAGLE_PROCESS_TOKEN (callerToken, added by Client.Call), and
// the window uses that terminal as the default desktop and session — "open it beside me".
//
// A path names a file on the host the caller runs on: a relative one is made absolute against the
// caller's cwd before it is sent, because neither the daemon nor the window knows that cwd.

type windowVerb struct {
	domain  string
	name    string
	desc    string
	primary string   // the field a bare CLI argument fills ("target": an id or a path, see classifyTarget)
	fields  []string // fields the verb accepts, from windowFields
	require []string
	target  bool // needs an id or a path (either field)
	ro      bool
	destroy bool
}

// windowPathFields hold a path on the caller's host; a relative one is made absolute before sending.
var windowPathFields = map[string]bool{"path": true, "repo": true, "cwd": true}

var windowFields = map[string]map[string]any{
	"path":       str("A file on this host. A relative path is taken against the caller's working directory."),
	"id":         str("The id a list or open call returned."),
	"line":       num("Line to put the cursor on (1-based)."),
	"column":     num("Column to put the cursor on (1-based)."),
	"desktop":    str("A desktop: its id or name. Omit for the desktop holding the caller's terminal, else the active one."),
	"text":       str("The editor's new contents (replaces the buffer; it is left unsaved)."),
	"kind":       str("Which kind to open (panel kinds lists them; a chat is acp or claude)."),
	"agent":      str("For an acp chat, the ACP agent to run: copilot (GitHub Copilot CLI), agy (Antigravity), opencode (the default), codex, cursor, or any ACP agent's command line."),
	"permission": str("For an acp chat, what it may do without asking: ask (the agent asks before each tool call), accept-edits (file edits approved, everything else asked), allow-all (every request approved, each recorded in the chat). allow-all from a terminal asks the user first in the BeagleTerm window (Allow/Deny on the calling terminal); declined or unanswered, the call fails with reason refused. Omit for the level remembered for this project and agent."),
	"repo":       str("Repository directory on this host. Omit for the caller terminal's working directory."),
	"cwd":        str("Directory on this host the agent starts in (acp, claude). Omit for the bound terminal's session directory."),
	"process":    str("A terminal on the desktop to bind it to (the processId terminal_list prints). Omit for the caller's."),
	"panel":      flag("Show it as a pane beside the caller's terminal instead of over the desktop: a video keeps playing while the user types, and a folder's files open in a pane beside it."),
	"discard":    flag("Drop unsaved changes. The window refuses this today: close a dirty editor in the window."),
	"maxWidth":   num("Widest the picture may be, in pixels (default 1600, 200-4096); it is scaled down to fit, never up."),
}

// dockColumn is dock move's `column`: windowFields' one is the editor's cursor column, a number.
var dockColumn = str("A dock column: its id, its 1-based position, or its type (preview or compact).")

// field is the schema of a field as this verb means it.
func (v *windowVerb) field(name string) map[string]any {
	if v.domain == "dock" && name == "column" {
		return dockColumn
	}
	return windowFields[name]
}

// windowFlagAliases are CLI spellings of a field (--max-width for maxWidth).
var windowFlagAliases = map[string]string{"max-width": "maxWidth"}

var windowDomains = []string{"editor", "viewer", "panel", "chat", "overlay", "dock", "window"}

var windowVerbs = []windowVerb{
	{domain: "editor", name: "open", desc: "Open a file of this host in an editor overlay in the BeagleTerm window (focuses it if already open). Returns its id.", primary: "path", fields: []string{"path", "line", "column", "desktop"}, require: []string{"path"}},
	{domain: "editor", name: "list", desc: "List the open editors with their path, desktop, host and whether they have unsaved changes.", fields: []string{"desktop"}, ro: true},
	{domain: "editor", name: "read", desc: "Read an open editor's buffer, unsaved changes included.", primary: "target", fields: []string{"id", "path"}, target: true, ro: true},
	{domain: "editor", name: "write", desc: "Replace an open editor's buffer with new text. The change is left unsaved for the user to see; editor save writes it.", primary: "target", fields: []string{"id", "path", "text"}, require: []string{"text"}, target: true},
	{domain: "editor", name: "save", desc: "Save an open editor's buffer to its file.", primary: "target", fields: []string{"id", "path"}, target: true},
	{domain: "editor", name: "close", desc: "Close an editor. An editor with unsaved changes is refused (reason dirty): save it, or let the user close it.", primary: "target", fields: []string{"id", "path", "discard"}, target: true, destroy: true},

	{domain: "viewer", name: "open", desc: "Open a file or folder of this host in a viewer overlay (images, video, PDF, markdown, …), or with panel as a pane beside the caller's terminal. Returns its id.", primary: "path", fields: []string{"path", "panel", "desktop"}, require: []string{"path"}},
	{domain: "viewer", name: "list", desc: "List the open viewers, overlays and panels.", fields: []string{"desktop"}, ro: true},
	{domain: "viewer", name: "close", desc: "Close a viewer (an overlay or a panel).", primary: "target", fields: []string{"id", "path"}, target: true, destroy: true},

	{domain: "panel", name: "kinds", desc: "List the widget panel kinds the window can open (git status, log, branches …) and whether each needs a repository.", ro: true},
	{domain: "panel", name: "open", desc: "Open a widget panel (e.g. a git view) on a desktop, bound to a repository of this host. Returns its id.", primary: "kind", fields: []string{"kind", "repo", "process", "desktop"}, require: []string{"kind"}},
	{domain: "panel", name: "list", desc: "List the open widget panels with their kind, repository and whether they are frozen.", fields: []string{"desktop"}, ro: true},
	{domain: "panel", name: "read", desc: "Read the data a widget panel is showing, as JSON.", primary: "id", fields: []string{"id"}, require: []string{"id"}, ro: true},
	{domain: "panel", name: "refresh", desc: "Have a widget panel re-read its repository.", primary: "id", fields: []string{"id"}, require: []string{"id"}},
	{domain: "panel", name: "close", desc: "Close a widget panel.", primary: "id", fields: []string{"id"}, require: []string{"id"}, destroy: true},

	{domain: "chat", name: "open", desc: "Open an agent chat overlay (acp or claude) on a desktop; agent picks the ACP agent, permission its approval level (ask | accept-edits | allow-all), cwd the directory it starts in. Returns its id.", primary: "kind", fields: []string{"kind", "agent", "permission", "cwd", "process", "desktop"}, require: []string{"kind"}},
	{domain: "chat", name: "list", desc: "List the agent chat overlays with their kind, owner terminal and state (a legacy copilot chat is a read-only transcript).", fields: []string{"desktop"}, ro: true},
	{domain: "chat", name: "close", desc: "Close an agent chat overlay.", primary: "id", fields: []string{"id"}, require: []string{"id"}, destroy: true},

	{domain: "overlay", name: "list", desc: "List everything shown over or beside a desktop — editors, viewers, panels, chats, browser panels, the dock — with its id and type.", fields: []string{"desktop"}, ro: true},
	{domain: "overlay", name: "focus", desc: "Bring an overlay forward in the window.", primary: "id", fields: []string{"id"}, require: []string{"id"}},

	{domain: "dock", name: "list", desc: "List the terminals in a desktop's dock with the column each is in, each desktop's dock columns (id, type: preview shows a terminal's live screen, compact a small icon with badges), and whether the dock is showing.", fields: []string{"desktop"}, ro: true},
	{domain: "dock", name: "move", desc: "Put a terminal in one of its desktop's dock columns (docking it if it was not): column is a column id, its 1-based position, or a type (preview or compact). Put work that needs watching in a preview column and work that can wait in a compact one.", primary: "process", fields: []string{"process", "column", "desktop"}, require: []string{"process", "column"}},
	{domain: "dock", name: "show", desc: "Show the dock."},
	{domain: "dock", name: "hide", desc: "Hide the dock."},

	{domain: "window", name: "screenshot", desc: "A PNG of the BeagleTerm window (that window only, never the screen) for diagnosing what it shows. With desktop, the window shows that desktop for the capture and switches back. The user sees a toast saying who took it.", fields: []string{"maxWidth", "desktop"}, ro: true},
}

func isWindowDomain(d string) bool {
	for _, x := range windowDomains {
		if x == d {
			return true
		}
	}
	return false
}

func findWindowVerb(domain, name string) *windowVerb {
	name = strings.ReplaceAll(name, "-", "_")
	for i := range windowVerbs {
		if windowVerbs[i].domain == domain && windowVerbs[i].name == name {
			return &windowVerbs[i]
		}
	}
	return nil
}

func windowVerbNames(domain string) []string {
	var names []string
	for _, v := range windowVerbs {
		if v.domain == domain {
			names = append(names, v.name)
		}
	}
	return names
}

// windowArgs validates a verb's arguments and makes its paths absolute. cwd is the caller's working
// directory; "" means the call goes to another host (--host), where this host's cwd means nothing, so
// a relative path is refused rather than resolved against the wrong machine.
func windowArgs(v *windowVerb, in map[string]any, cwd string) (map[string]any, error) {
	accepted := map[string]bool{}
	for _, f := range v.fields {
		accepted[f] = true
	}
	out := map[string]any{}
	var unknown []string
	for k := range in {
		if !accepted[k] {
			unknown = append(unknown, k)
		}
	}
	if len(unknown) > 0 {
		return nil, unknownArgsError(v.domain+" "+v.name, unknown, v.fields)
	}
	// Dropped as "not given", a blank one of these would act on the active desktop or the caller's repository.
	if err := checkTargetIDs(in, []string{"id", "path", "process", "desktop", "repo"}); err != nil {
		return nil, err
	}
	for k, val := range in {
		if s, ok := val.(string); ok && s == "" && k != "text" { // empty text clears a buffer
			continue
		}
		out[k] = val
	}
	// A flag is a boolean. An agent's MCP client may send one as a string (the ui tool's args schema is
	// a bare object, so nothing tells it the type): `panel: "true"` reached the window, which reads only
	// `true`, and opened an overlay where a panel was asked for. "true"/"false" become the boolean;
	// anything else is refused rather than read as "no".
	for k, val := range out {
		if windowFields[k]["type"] != "boolean" {
			continue
		}
		switch b := val.(type) {
		case bool:
		case string:
			switch strings.ToLower(strings.TrimSpace(b)) {
			case "true":
				out[k] = true
			case "false":
				out[k] = false
			default:
				return nil, fmt.Errorf("%s must be true or false", k)
			}
		default:
			return nil, fmt.Errorf("%s must be true or false", k)
		}
	}
	// The window reads dock move's column as text; an MCP client may send a position as a number.
	if n, ok := out["column"].(float64); ok && v.domain == "dock" {
		out["column"] = strconv.FormatFloat(n, 'f', -1, 64)
	}
	for f := range windowPathFields {
		p, ok := out[f].(string)
		if !ok || filepath.IsAbs(p) {
			continue
		}
		if cwd == "" {
			return nil, fmt.Errorf("%s %q is relative; give an absolute path when calling another host", f, p)
		}
		out[f] = filepath.Clean(filepath.Join(cwd, p))
	}
	for _, r := range v.require {
		if _, ok := out[r]; !ok {
			return nil, fmt.Errorf("%s %s needs %s", v.domain, v.name, r)
		}
	}
	if v.target && out["id"] == nil && out["path"] == nil {
		return nil, fmt.Errorf("%s %s needs an id or a path", v.domain, v.name)
	}
	if v.domain == "chat" && v.name == "open" {
		switch out["kind"] {
		case "acp":
			if p, ok := out["permission"]; ok {
				switch p {
				case "ask", "accept-edits", "allow-all":
				default:
					return nil, fmt.Errorf("permission must be ask, accept-edits or allow-all")
				}
			}
		case "claude":
			if _, ok := out["agent"]; ok {
				return nil, fmt.Errorf("agent applies to an acp chat only")
			}
			if _, ok := out["permission"]; ok {
				return nil, fmt.Errorf("permission applies to an acp chat only")
			}
		default:
			return nil, fmt.Errorf("chat kind must be acp or claude")
		}
	}
	return out, nil
}

// unknownArgsError refuses arguments a verb does not take. They used to be dropped without a word,
// so a call this build does not understand still "worked" and did something else: `ui chat open
// {kind:"acp", agent:"agy"}` sent to a bctl from before `agent` existed opened the default
// agent, because the one argument that mattered never left this process. A refusal names what the
// verb does take, and says when this binary was replaced by an upgrade since it started (an MCP
// server outlives the install it was started from).
func unknownArgsError(verb string, unknown, accepted []string) error {
	sort.Strings(unknown)
	takes := "no arguments"
	if len(accepted) > 0 {
		takes = strings.Join(accepted, ", ")
	}
	msg := fmt.Sprintf("%s does not take %s (it takes %s)", verb, strings.Join(unknown, ", "), takes)
	if note := staleBinaryNote(); note != "" {
		msg += ". " + note
	}
	return errors.New(msg)
}

// classifyTarget decides whether a bare CLI argument for an id-or-path verb names a file (sent as
// path, made absolute) or an open overlay's id. A path is anything that looks like one — absolute,
// ./ ../ or ~, a separator — or exists relative to cwd; everything else is an id, which the window
// still matches against open paths by suffix, so `bctl editor read main.go` finds the editor.
func classifyTarget(arg, cwd string) string {
	if filepath.IsAbs(arg) || strings.HasPrefix(arg, ".") || strings.HasPrefix(arg, "~") ||
		strings.ContainsAny(arg, `/\`) {
		return "path"
	}
	if cwd != "" {
		if _, err := os.Stat(filepath.Join(cwd, arg)); err == nil {
			return "path"
		}
	}
	return "id"
}

// windowCall sends one verb to the window through c's daemon and returns the window's answer.
// timeoutMs, when positive, is the daemon's wait for the window (it clamps it to 1-120 s).
func windowCall(c caller, domain, cmd string, args map[string]any, timeoutMs float64) (json.RawMessage, error) {
	params := map[string]any{"domain": domain, "cmd": cmd, "args": args}
	if timeoutMs > 0 {
		params["timeoutMs"] = int(timeoutMs)
	}
	return c.Call("window.call", params)
}

// describeWindowError is the daemon's refusal as it said it: its fixed message, its reason and the
// window's short detail when it gave one. The daemon never forwards a window's free text, and neither
// does this.
func describeWindowError(err error) (string, int) {
	var rpcErr *RPCError
	if !errors.As(err, &rpcErr) {
		return err.Error(), 1
	}
	msg := rpcErr.Message
	reason := rpcErr.Reason()
	if reason != "" {
		msg += " (" + reason + ")"
	}
	if d := rpcErr.dataString("detail"); d != "" {
		msg += ": " + d
	}
	if rpcErr.Code == -32601 {
		msg = "this host's session server does not know window.call yet; reconnect from the window to update it"
	}
	if reason == "not-found" {
		return msg, exitNotFound
	}
	return msg, exitStatusFor(msg)
}

// maxWindowText bounds `editor write` from stdin; it matches the daemon's file cap
// (FileRpcHandler.MaxFileBytes), so nothing bigger than the window could save is read into memory.
const maxWindowText = 50 << 20

func readWindowText(r io.Reader) (string, error) {
	b, err := io.ReadAll(io.LimitReader(r, maxWindowText+1))
	if err != nil {
		return "", err
	}
	if len(b) > maxWindowText {
		return "", fmt.Errorf("text on stdin is larger than %d MB", maxWindowText>>20)
	}
	return string(b), nil
}

// stdinIsPiped reports whether stdin is a pipe or file rather than a terminal.
func stdinIsPiped() bool {
	st, err := os.Stdin.Stat()
	return err == nil && st.Mode()&os.ModeCharDevice == 0
}

// parseWindowCLI reads `<verb> [value] [--field value …] [--timeout s]` into the verb's raw arguments
// (before windowArgs). stdin supplies editor write's text when --text did not.
func parseWindowCLI(v *windowVerb, rest []string, cwd string, stdin func() (string, bool, error)) (map[string]any, float64, error) {
	fields := map[string]bool{}
	for _, f := range v.fields {
		fields[f] = true
	}
	out := map[string]any{}
	var timeoutMs float64
	var positional []string
	for i := 0; i < len(rest); i++ {
		a := rest[i]
		if !strings.HasPrefix(a, "--") {
			positional = append(positional, a)
			continue
		}
		name, value, hasValue := strings.Cut(strings.TrimPrefix(a, "--"), "=")
		if alias, ok := windowFlagAliases[name]; ok {
			name = alias
		}
		next := func() (string, error) {
			if hasValue {
				return value, nil
			}
			if i+1 >= len(rest) {
				return "", fmt.Errorf("--%s needs a value", name)
			}
			i++
			return rest[i], nil
		}
		switch {
		case name == "json":
			continue
		case name == "timeout":
			s, err := next()
			if err != nil {
				return nil, 0, err
			}
			secs, err := strconv.ParseFloat(s, 64)
			if err != nil || secs <= 0 {
				return nil, 0, errors.New("--timeout needs seconds")
			}
			timeoutMs = secs * 1000
			continue
		case !fields[name]:
			return nil, 0, fmt.Errorf("%s %s does not take --%s", v.domain, v.name, name)
		}
		switch v.field(name)["type"] {
		case "boolean":
			out[name] = true
		case "number":
			s, err := next()
			if err != nil {
				return nil, 0, err
			}
			n, err := strconv.ParseFloat(s, 64)
			if err != nil {
				return nil, 0, fmt.Errorf("--%s needs a number", name)
			}
			out[name] = n
		default:
			s, err := next()
			if err != nil {
				return nil, 0, err
			}
			out[name] = s
		}
	}
	// `dock move <process> <column>`: the last word is the column unless --column named it.
	if v.domain == "dock" && v.name == "move" && out["column"] == nil &&
		(len(positional) > 1 || len(positional) == 1 && out["process"] != nil) {
		out["column"] = positional[len(positional)-1]
		positional = positional[:len(positional)-1]
	}
	if len(positional) > 0 {
		switch v.primary {
		case "":
			return nil, 0, fmt.Errorf("%s %s takes no argument", v.domain, v.name)
		case "target":
			if len(positional) > 1 {
				return nil, 0, fmt.Errorf("%s %s takes one id or path (text goes in --text or on stdin)", v.domain, v.name)
			}
			out[classifyTarget(positional[0], cwd)] = positional[0]
		default:
			if out[v.primary] != nil {
				return nil, 0, fmt.Errorf("%s %s takes its %s once: a word or --%s", v.domain, v.name, v.primary, v.primary)
			}
			out[v.primary] = strings.Join(positional, " ")
		}
	}
	if fields["text"] && out["text"] == nil && stdin != nil {
		text, ok, err := stdin()
		if err != nil {
			return nil, 0, err
		}
		if ok {
			out["text"] = text
		}
	}
	return out, timeoutMs, nil
}

func windowUsage(domain string) string {
	return fmt.Sprintf("Usage: bctl %s <%s> [value] [--field value] [--timeout s] [--host URI]",
		domain, strings.Join(windowVerbNames(domain), "|"))
}

func init() {
	for domain, words := range map[string]map[string]int{
		"editor":  {"open": 1, "read": 1, "write": 1, "save": 1, "close": 1},
		"viewer":  {"open": 1, "close": 1},
		"panel":   {"open": 1, "read": 1, "refresh": 1, "close": 1},
		"chat":    {"open": 1, "close": 1},
		"overlay": {"focus": 1},
		"dock":    {"move": 2},
	} {
		declareTargets(domain, words)
	}
}

// cmdWindow implements `bctl <editor|viewer|panel|chat|overlay|dock> <verb> …`.
//
//	bctl editor open src/main.go --line 40
//	bctl editor read main.go
//	git show HEAD:README.md | bctl editor write README.md
//	bctl panel open gitStatus
//	bctl overlay list
//	bctl dock hide
//	bctl window screenshot --out ui.png   (also: bctl screenshot)
func cmdWindow(domain string, args []string) {
	if len(args) == 0 || args[0] == "help" || args[0] == "--help" {
		if len(args) == 0 {
			fatal(domain + " requires a verb\n" + windowUsage(domain))
		}
		fmt.Fprintln(os.Stderr, windowUsage(domain))
		for _, v := range windowVerbs {
			if v.domain == domain {
				fmt.Fprintf(os.Stderr, "  %-8s %s\n", v.name, v.desc)
			}
		}
		return
	}
	v := findWindowVerb(domain, args[0])
	if v == nil {
		fatal(fmt.Sprintf("unknown %s verb %q (see bctl %s help)", domain, args[0], domain))
	}
	host, rest := takeHostFlag(args[1:])
	rest, pretty, _ := parseFlagsAndArgs(rest)
	cwd := ""
	if host == "" {
		cwd, _ = os.Getwd()
	}
	stdin := func() (string, bool, error) {
		if !stdinIsPiped() {
			return "", false, nil
		}
		s, err := readWindowText(os.Stdin)
		return s, err == nil, err
	}
	shot := v.domain == "window" && v.name == "screenshot"
	out := ""
	if shot {
		out, rest = takeOutFlag(rest)
	}
	raw, timeoutMs, err := parseWindowCLI(v, rest, cwd, stdin)
	if err != nil {
		fatal(err.Error())
	}
	wargs, err := windowArgs(v, raw, cwd)
	if err != nil {
		if v.domain == "editor" && v.name == "write" && raw["text"] == nil {
			fatal(err.Error() + " (--text \"…\" or pipe it on stdin)")
		}
		fatal(err.Error())
	}
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	reply, err := windowCall(client, v.domain, v.name, wargs, timeoutMs)
	if err != nil {
		msg, code := describeWindowError(err)
		fmt.Fprintf(os.Stderr, "bctl: %s\n", msg)
		os.Exit(code)
	}
	if shot {
		line, err := writeScreenshot(reply, out, time.Now())
		if err != nil {
			fatal(err.Error())
		}
		fmt.Println(line)
		return
	}
	outputJSON(json.RawMessage(reply), pretty)
}

// takeOutFlag removes `--out <file>` / `--out=<file>` (or -o) from a screenshot's arguments; it is
// where the CLI writes the picture, not an argument the window sees.
func takeOutFlag(args []string) (string, []string) {
	out := ""
	var rest []string
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case (a == "--out" || a == "-o") && i+1 < len(args):
			i++
			out = args[i]
		case strings.HasPrefix(a, "--out="):
			out = strings.TrimPrefix(a, "--out=")
		default:
			rest = append(rest, a)
		}
	}
	return out, rest
}

// screenshotReply is the window's answer to `window screenshot`.
type screenshotReply struct {
	PNG     string `json:"png"`
	Width   int    `json:"width"`
	Height  int    `json:"height"`
	Desktop string `json:"desktop,omitempty"`
}

var pngMagic = []byte{0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A}

// decodeScreenshot reads the window's answer into PNG bytes, refusing anything that is not one.
func decodeScreenshot(reply json.RawMessage) ([]byte, screenshotReply, error) {
	var r screenshotReply
	if err := json.Unmarshal(reply, &r); err != nil || r.PNG == "" {
		return nil, r, errors.New("the window's answer carried no picture")
	}
	png, err := base64.StdEncoding.DecodeString(r.PNG)
	if err != nil || !bytes.HasPrefix(png, pngMagic) {
		return nil, r, errors.New("the window's answer is not a PNG")
	}
	return png, r, nil
}

// writeScreenshot writes the picture to out (default ./beagleterm-<time>.png) and returns the line
// to print: the path, its size in pixels and bytes. The file is the user's only (0600): the window
// can show any host's terminals.
func writeScreenshot(reply json.RawMessage, out string, now time.Time) (string, error) {
	png, r, err := decodeScreenshot(reply)
	if err != nil {
		return "", err
	}
	if out == "" {
		out = "beagleterm-" + now.Format("20060102-150405") + ".png"
	}
	if err := os.WriteFile(out, png, 0o600); err != nil {
		return "", fmt.Errorf("could not write %s: %v", out, err)
	}
	if abs, err := filepath.Abs(out); err == nil {
		out = abs
	}
	return fmt.Sprintf("%s (%dx%d, %d bytes)", out, r.Width, r.Height, len(png)), nil
}
