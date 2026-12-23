package main

import (
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
)

// The fake tmux. The daemon ships this binary a second time as tmux-shim/tmux, puts that directory
// first on every terminal's PATH and sets TMUX / TMUX_PANE (FakeTmuxEnvironment.cs), so a program
// built to drive tmux — Claude Code's agent teams, scripts that `send-keys` and `capture-pane` —
// drives BeagleTerm instead. Under the name `tmux` it answers the subset those programs use from the
// daemon's pane.* RPCs; a new pane comes up as a tile beside the terminal that opened it.
//
// tmux with no command, new-session and attach are a person running tmux, not an agent: they go to
// the real tmux on PATH (with TMUX unset), or fail with a message saying where they are.

const fakeTmuxVersion = "tmux 3.4"

// tmuxCaller is the daemon connection; a fake in tests.
type tmuxCaller interface {
	Call(method string, params any) (json.RawMessage, error)
}

type tmuxRun struct {
	daemon func() (tmuxCaller, error)
	conn   tmuxCaller
	env    func(string) string
	cwd    func() (string, error)
	out    io.Writer
	errOut io.Writer
	// current is the pane this invocation last opened or selected: a later command in the same
	// invocation with no -t means it, as in tmux (tmux_layout.go).
	current string
	// socket is "-L" or "-S" when the command line named a tmux server of its own, which only a real
	// tmux serves.
	socket string
}

// isTmuxName reports whether this binary was started as `tmux` (tmux-shim/tmux[.exe]).
func isTmuxName(arg0 string) bool {
	// A Windows path can reach a Linux build (and vice versa): take the last segment on either separator.
	base := strings.ToLower(filepath.Base(strings.ReplaceAll(arg0, `\`, "/")))
	return strings.TrimSuffix(base, ".exe") == "tmux"
}

// tmuxMain is the entry point under the tmux name, and for `bctl tmux …`.
func tmuxMain(args []string) int {
	r := &tmuxRun{
		daemon: func() (tmuxCaller, error) { return ConnectDaemon() },
		env:    os.Getenv,
		cwd:    os.Getwd,
		out:    os.Stdout,
		errOut: os.Stderr,
	}
	code, passthrough := r.run(args)
	if passthrough {
		return realTmux(args, r.socket)
	}
	return code
}

func (r *tmuxRun) call(method string, params any) (json.RawMessage, error) {
	if r.conn == nil {
		c, err := r.daemon()
		if err != nil {
			return nil, err
		}
		r.conn = c
	}
	// Every pane.* call says which pane it comes from: the daemon decides what that pane may end
	// (its own session's panes, never another desktop's) and what a bare target means. A fact,
	// never a decision made here.
	if m, ok := params.(map[string]any); ok && strings.HasPrefix(method, "pane.") {
		if p := r.env("TMUX_PANE"); p != "" {
			if _, set := m["caller"]; !set {
				m["caller"] = p
			}
		}
	}
	return r.conn.Call(method, params)
}

func (r *tmuxRun) fail(format string, a ...any) int {
	fmt.Fprintf(r.errOut, format+"\n", a...)
	return 1
}

// ownServer reports whether -S path / -L name names the server $TMUX points at (BeagleTerm's): -S
// with $TMUX's socket path, or -L with that socket's file name (tmux's -L default is the default
// server, which BeagleTerm's tmux stands in for).
func (r *tmuxRun) ownServer(flag, value string) bool {
	socket, _, _ := strings.Cut(r.env("TMUX"), ",")
	if socket == "" || value == "" {
		return false
	}
	if flag == "-S" {
		return filepath.Clean(value) == filepath.Clean(socket)
	}
	return value == filepath.Base(strings.ReplaceAll(socket, `\`, "/"))
}

// run executes a tmux command line. passthrough means "this is for the real tmux".
func (r *tmuxRun) run(args []string) (code int, passthrough bool) {
	i := 0
	for i < len(args) && strings.HasPrefix(args[i], "-") && args[i] != "-" {
		a := args[i]
		if a == "--" {
			i++
			break
		}
		switch {
		case a == "-V":
			fmt.Fprintln(r.out, fakeTmuxVersion)
			return 0, false
		case a == "-C" || a == "-CC":
			return r.fail("BeagleTerm's tmux has no control mode"), false
		case strings.HasPrefix(a, "-L") || strings.HasPrefix(a, "-S"):
			// A named server (-L name) or socket (-S path) is a tmux server of the script's own, never
			// BeagleTerm's panes: `tmux -L test kill-pane -t %1` must not end BeagleTerm's %1. The real
			// tmux serves it, or nothing does (realTmux says so). The exception is our own server
			// named back to us: Claude Code passes the socket from $TMUX as -S.
			value := a[2:]
			if value == "" && i+1 < len(args) {
				i++
				value = args[i]
			}
			if !r.ownServer(a[:2], value) {
				r.socket = a[:2]
				return 0, true
			}
		case len(a) == 2 && strings.ContainsRune("fcT", rune(a[1])):
			i++ // the value
		}
		i++
	}
	cmds := splitTmuxCommands(args[min(i, len(args)):])
	if len(cmds) == 0 {
		return 0, true
	}
	for _, c := range cmds {
		name := tmuxAlias(c[0])
		if name == "new-session" && r.env("TMUX_PANE") != "" {
			// Detached, from inside BeagleTerm: a new desktop, like new-window. Attached is a person
			// starting tmux, which the real one serves.
			if o := parseTmuxOpts(c[1:], "cnstxyFeX"); o.flags['d'] {
				if code := r.newWindow(o, true); code != 0 {
					return code, false
				}
				continue
			}
		}
		if name == "new-session" || name == "attach-session" {
			return 0, true
		}
		if code := r.command(name, c[1:]); code != 0 {
			return code, false
		}
	}
	return 0, false
}

// splitTmuxCommands splits on standalone ";" (the shell's `\;`) and on a trailing "\;"/";" of an argument.
func splitTmuxCommands(args []string) [][]string {
	var out [][]string
	var cur []string
	flush := func() {
		if len(cur) > 0 {
			out = append(out, cur)
		}
		cur = nil
	}
	for _, a := range args {
		switch {
		case a == ";" || a == `\;`:
			flush()
		case len(a) > 1 && strings.HasSuffix(a, `\;`):
			cur = append(cur, strings.TrimSuffix(a, `\;`))
			flush()
		default:
			cur = append(cur, a)
		}
	}
	flush()
	return out
}

var tmuxAliases = map[string]string{
	"splitw": "split-window", "send": "send-keys", "capturep": "capture-pane", "lsp": "list-panes",
	"killp": "kill-pane", "display": "display-message", "respawnp": "respawn-pane", "selectp": "select-pane",
	"set": "set-option", "setw": "set-window-option", "show": "show-options", "showw": "show-window-options",
	"selectl": "select-layout", "resizep": "resize-pane", "has": "has-session", "new": "new-session",
	"attach": "attach-session", "a": "attach-session", "at": "attach-session", "lsw": "list-windows",
	"ls": "list-sessions", "neww": "new-window", "killw": "kill-window", "renamew": "rename-window",
}

func tmuxAlias(name string) string {
	if full, ok := tmuxAliases[name]; ok {
		return full
	}
	return name
}

// tmuxOpts is getopt over one command's arguments: `valued` lists the letters that take a value.
type tmuxOpts struct {
	flags map[byte]bool
	vals  map[byte]string
	multi map[byte][]string
	rest  []string
}

func parseTmuxOpts(args []string, valued string) tmuxOpts {
	o := tmuxOpts{flags: map[byte]bool{}, vals: map[byte]string{}, multi: map[byte][]string{}}
	i := 0
	for ; i < len(args); i++ {
		a := args[i]
		if a == "--" {
			i++
			break
		}
		if len(a) < 2 || a[0] != '-' {
			break
		}
		for j := 1; j < len(a); j++ {
			c := a[j]
			if strings.IndexByte(valued, c) < 0 {
				o.flags[c] = true
				continue
			}
			v := a[j+1:]
			if v == "" && i+1 < len(args) {
				i++
				v = args[i]
			}
			o.vals[c] = v
			o.multi[c] = append(o.multi[c], v)
			break
		}
	}
	o.rest = args[min(i, len(args)):]
	return o
}

func (r *tmuxRun) command(name string, args []string) int {
	if code, handled := r.messageCommand(name, args); handled { // tmux_msg.go
		return code
	}
	switch name {
	case "split-window":
		return r.splitWindow(parseTmuxOpts(args, "tlpcFe"))
	case "new-window":
		return r.newWindow(parseTmuxOpts(args, "tcnFe"), false)
	case "select-layout":
		return r.selectLayout(parseTmuxOpts(args, "t"))
	case "resize-pane":
		return r.resizePane(parseTmuxOpts(args, "txy"))
	case "swap-pane":
		return r.swapPane(parseTmuxOpts(args, "st"))
	case "break-pane":
		return r.breakPane(parseTmuxOpts(args, "stnF"))
	case "join-pane", "move-pane":
		return r.joinPane(name, parseTmuxOpts(args, "stlp"))
	case "rename-window":
		return r.renameWindow(parseTmuxOpts(args, "t"))
	case "respawn-pane":
		return r.onNamedPane(r.respawnPane, parseTmuxOpts(args, "tce"))
	case "send-keys":
		return r.onNamedPane(r.sendKeys, parseTmuxOpts(args, "tN"))
	case "capture-pane":
		return r.capturePane(parseTmuxOpts(args, "tSEb"))
	case "list-panes":
		return r.listPanes(parseTmuxOpts(args, "tFf"))
	case "list-windows":
		return r.listWindows(parseTmuxOpts(args, "tFf"))
	case "list-sessions":
		o := parseTmuxOpts(args, "Ff")
		return r.printFormat(o.vals['F'], "#{session_name}: 1 windows (attached)", "")
	case "kill-pane":
		return r.onNamedPane(r.killPane, parseTmuxOpts(args, "t"))
	case "display-message":
		return r.displayMessage(parseTmuxOpts(args, "tFcd"))
	case "select-pane":
		return r.selectPaneLayout(parseTmuxOpts(args, "tTP"))
	case "show-options", "show-window-options":
		return r.showOptions(parseTmuxOpts(args, "t"))
	case "has-session", "start-server", "set-option", "set-window-option",
		"refresh-client", "set-hook", "bind-key", "unbind-key", "source-file", "set-environment",
		"select-window", "last-pane":
		return 0 // nothing to configure; which desktop shows is the person's choice
	}
	return r.fail("unknown command: %s", name)
}

// ---- targets ------------------------------------------------------------------------------------

// onNamedPane runs a command that ends a pane or types into one, refusing a -t that was given blank. tmux
// reads a blank -t as the current pane, so `kill-pane -t "$PANE"` with PANE unset ends a pane nobody named;
// this is a deliberate difference (docs/design/live-panes/TMUX-LAYOUT.md). No -t is still the current pane.
func (r *tmuxRun) onNamedPane(run func(tmuxOpts) int, o tmuxOpts) int {
	if t, given := o.vals['t']; given && strings.TrimSpace(t) == "" {
		return r.fail("can't find pane: %s", t)
	}
	return run(o)
}

// paneTarget turns a tmux target into what the daemon takes (%N or @N); empty is the caller's pane.
func (r *tmuxRun) paneTarget(t string) (string, error) {
	if t == "" || t == "." {
		if p := r.env("TMUX_PANE"); p != "" {
			return p, nil
		}
		return "", errors.New("no current pane (TMUX_PANE is not set)")
	}
	if strings.HasPrefix(t, "%") || strings.HasPrefix(t, "@") {
		return t, nil
	}
	// session:window.pane, window.pane, :window, or a bare pane index in the current window.
	rest := t
	if k := strings.IndexByte(rest, ':'); k >= 0 {
		rest = rest[k+1:]
	}
	window, pane, hasPane := strings.Cut(rest, ".")
	if !strings.Contains(t, ":") && !hasPane {
		if _, err := strconv.Atoi(window); err != nil {
			return window, nil // a window by name (new-window -n); the daemon resolves it
		}
		pane, window, hasPane = window, "", true
	}
	winTarget := ""
	switch {
	case window == "":
		cur, err := r.paneTarget("")
		if err != nil {
			return "", err
		}
		winTarget = cur
	case strings.HasPrefix(window, "@"):
		winTarget = window
	default:
		if _, err := strconv.Atoi(window); err != nil {
			winTarget = window // by name
		} else {
			winTarget = "@" + window
		}
	}
	if !hasPane || pane == "" {
		return winTarget, nil
	}
	if strings.HasPrefix(pane, "%") {
		return pane, nil
	}
	idx, err := strconv.Atoi(pane)
	if err != nil {
		return "", fmt.Errorf("can't find pane: %s", pane)
	}
	w, err := r.window(winTarget)
	if err != nil {
		return "", err
	}
	for _, p := range w.Panes {
		if p.Index == idx {
			return p.PaneID, nil
		}
	}
	return "", fmt.Errorf("can't find pane: %s", pane)
}

type paneRow struct {
	PaneID    string  `json:"paneId"`
	Index     int     `json:"index"`
	ProcessID string  `json:"processId"`
	Pid       *int    `json:"pid"`
	Command   string  `json:"command"`
	Cols      *int    `json:"cols"`
	Rows      *int    `json:"rows"`
	Title     *string `json:"title"`
	Cwd       *string `json:"cwd"`
	Active    bool    `json:"active"`
}

type windowInfo struct {
	WindowID     string    `json:"windowId"`
	WindowName   string    `json:"windowName"`
	Focus        string    `json:"focus"`
	Panes        []paneRow `json:"panes"`
	DefaultShell string    `json:"defaultShell"`
}

func (r *tmuxRun) window(target string) (*windowInfo, error) {
	raw, err := r.call("pane.list", map[string]any{"target": target})
	if err != nil {
		return nil, tmuxError(err, target)
	}
	var w windowInfo
	if err := json.Unmarshal(raw, &w); err != nil {
		return nil, err
	}
	return &w, nil
}

// focusRow is the pane a target names within its window.
func (w *windowInfo) focusRow() *paneRow {
	for i := range w.Panes {
		if w.Panes[i].PaneID == w.Focus {
			return &w.Panes[i]
		}
	}
	if len(w.Panes) > 0 {
		return &w.Panes[0]
	}
	return nil
}

// tmuxError words a daemon refusal the way tmux does.
func tmuxError(err error, target string) error {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err
	}
	switch rpc.Reason() {
	case "no-pane":
		return fmt.Errorf("can't find pane: %s", target)
	case "other-session", "session-leader", "held-elsewhere":
		// A refusal of a destructive verb (kill-pane, respawn-pane, join-pane -s): BeagleTerm's tmux
		// ends only panes of the caller's own session.
		pane := rpc.dataString("target")
		if pane == "" {
			pane = target
		}
		return fmt.Errorf("refused: pane %s: %s (BeagleTerm's tmux ends only your own session's panes; "+
			"bctl term kill <id> ends a terminal you hold)", pane, refusalWords(rpc.Reason()))
	}
	return err
}

// ---- formats ------------------------------------------------------------------------------------

func (r *tmuxRun) paneVars(w *windowInfo, p *paneRow) map[string]string {
	v := map[string]string{
		"session_name": "beagle", "session_id": "$0", "session_windows": "1", "session_attached": "1",
		"window_id": w.WindowID, "window_index": strings.TrimPrefix(w.WindowID, "@"),
		"window_panes": strconv.Itoa(len(w.Panes)), "window_active": "1", "window_layout": "",
		"version": strings.TrimPrefix(fakeTmuxVersion, "tmux "), "pane_dead": "0", "pane_in_mode": "0",
	}
	if host, err := os.Hostname(); err == nil {
		v["host"] = host
		v["host_short"], _, _ = strings.Cut(host, ".")
	}
	if w.WindowName != "" {
		v["window_name"] = w.WindowName
	} else if len(w.Panes) > 0 {
		v["window_name"] = rowName(&w.Panes[0])
	}
	if p == nil {
		return v
	}
	v["pane_id"] = p.PaneID
	v["pane_index"] = strconv.Itoa(p.Index)
	v["pane_current_command"] = commandName(p.Command)
	v["pane_start_command"] = p.Command
	v["pane_active"] = boolStr(p.Active)
	v["pane_title"] = rowName(p)
	if p.Pid != nil {
		v["pane_pid"] = strconv.Itoa(*p.Pid)
	}
	if p.Cols != nil {
		v["pane_width"] = strconv.Itoa(*p.Cols)
	}
	if p.Rows != nil {
		v["pane_height"] = strconv.Itoa(*p.Rows)
	}
	if p.Cwd != nil {
		v["pane_current_path"] = *p.Cwd
	}
	return v
}

func rowName(p *paneRow) string {
	if p.Title != nil && *p.Title != "" {
		return *p.Title
	}
	return commandName(p.Command)
}

func commandName(cmd string) string {
	base := filepath.Base(strings.ReplaceAll(cmd, `\`, "/"))
	return strings.TrimSuffix(base, ".exe")
}

func boolStr(b bool) string {
	if b {
		return "1"
	}
	return "0"
}

var tmuxShortVars = map[byte]string{
	'S': "session_name", 'I': "window_index", 'P': "pane_index", 'D': "pane_id", 'W': "window_name",
	'T': "pane_title", 'H': "host", 'h': "host_short", 'F': "window_flags",
}

// expandFormat expands #{var}, #{?cond,then,else}, the one-letter #X forms and ##.
func expandFormat(f string, vars map[string]string) string {
	var b strings.Builder
	for i := 0; i < len(f); i++ {
		if f[i] != '#' || i+1 >= len(f) {
			b.WriteByte(f[i])
			continue
		}
		next := f[i+1]
		switch {
		case next == '#':
			b.WriteByte('#')
			i++
		case next == '{':
			end := matchBrace(f, i+1)
			if end < 0 {
				b.WriteString(f[i:])
				return b.String()
			}
			b.WriteString(expandItem(f[i+2:end], vars))
			i = end
		case tmuxShortVars[next] != "":
			b.WriteString(vars[tmuxShortVars[next]])
			i++
		default:
			b.WriteByte('#')
		}
	}
	return b.String()
}

// matchBrace returns the index of the } closing the { at open, nesting counted.
func matchBrace(f string, open int) int {
	depth := 0
	for j := open; j < len(f); j++ {
		switch f[j] {
		case '{':
			depth++
		case '}':
			depth--
			if depth == 0 {
				return j
			}
		}
	}
	return -1
}

func expandItem(item string, vars map[string]string) string {
	if strings.HasPrefix(item, "?") {
		parts := splitTopLevel(item[1:])
		cond := expandFormat("#{"+parts[0]+"}", vars)
		if len(parts) >= 3 {
			if cond != "" && cond != "0" {
				return expandFormat(parts[1], vars)
			}
			return expandFormat(parts[2], vars)
		}
		if len(parts) == 2 && cond != "" && cond != "0" {
			return expandFormat(parts[1], vars)
		}
		return ""
	}
	return vars[item]
}

// splitTopLevel splits on commas that are not inside a nested #{…}.
func splitTopLevel(s string) []string {
	var parts []string
	depth, start := 0, 0
	for j := 0; j < len(s); j++ {
		switch s[j] {
		case '{':
			depth++
		case '}':
			depth--
		case ',':
			if depth == 0 {
				parts = append(parts, s[start:j])
				start = j + 1
			}
		}
	}
	return append(parts, s[start:])
}

func (r *tmuxRun) printFormat(format, def, target string) int {
	if format == "" {
		format = def
	}
	var w *windowInfo
	var p *paneRow
	if strings.Contains(format, "#") && needsPane(format) {
		t, err := r.paneTarget(target)
		if err != nil {
			return r.fail("%v", err)
		}
		if w, err = r.window(t); err != nil {
			return r.fail("%v", err)
		}
		p = w.focusRow()
	} else {
		w = &windowInfo{}
	}
	fmt.Fprintln(r.out, expandFormat(format, r.paneVars(w, p)))
	return 0
}

// needsPane is false for formats that only name the session, so `display -p '#S'` needs no daemon.
func needsPane(format string) bool {
	stripped := strings.NewReplacer("#{session_name}", "", "#S", "", "#{session_id}", "", "##", "").Replace(format)
	return strings.Contains(stripped, "#")
}

// ---- commands -----------------------------------------------------------------------------------

func (r *tmuxRun) startCwd(o tmuxOpts) string {
	if c := o.vals['c']; c != "" {
		return c
	}
	if wd, err := r.cwd(); err == nil {
		return wd
	}
	return ""
}

func (r *tmuxRun) splitWindow(o tmuxOpts) int {
	if code, refused := r.unsupported("split-window", o, "I"); refused {
		return code
	}
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	params := map[string]any{"target": target, "argv": o.rest, "cwd": r.startCwd(o)}
	if err := r.splitParams(o, target, params); err != nil {
		return r.fail("%v", err)
	}
	if o.flags['d'] {
		params["detached"] = true
	}
	raw, err := r.call("pane.split", params)
	if err != nil {
		return r.fail("%v", tmuxError(err, target))
	}
	var reply struct {
		PaneID string `json:"paneId"`
	}
	_ = json.Unmarshal(raw, &reply)
	if !o.flags['d'] && reply.PaneID != "" {
		r.current = reply.PaneID
	}
	return r.printNew(o, reply.PaneID)
}

func (r *tmuxRun) respawnPane(o tmuxOpts) int {
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	params := map[string]any{"target": target, "argv": o.rest, "kill": o.flags['k']}
	if c := o.vals['c']; c != "" {
		params["cwd"] = c
	}
	if _, err := r.call("pane.respawn", params); err != nil {
		var rpc *RPCError
		if errors.As(err, &rpc) && rpc.Reason() == "pane-active" {
			return r.fail("respawn pane failed: pane %s still active", target)
		}
		return r.fail("%v", tmuxError(err, target))
	}
	return 0
}

// killPane is kill-pane. Which panes end, and which are kept, is the daemon's decision: -a sends the
// target with others:true, and the daemon picks the rest of the target's window, keeps the leaders
// and the panes this caller may not end, and says which.
func (r *tmuxRun) killPane(o tmuxOpts) int {
	target, err := r.currentTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	params := map[string]any{"target": target}
	if o.flags['a'] {
		params["others"] = true
	}
	raw, err := r.call("pane.kill", params)
	if err != nil {
		return r.fail("%v", tmuxError(err, target))
	}
	var reply struct {
		Kept []struct {
			PaneID string `json:"paneId"`
			Reason string `json:"reason"`
		} `json:"kept"`
	}
	_ = json.Unmarshal(raw, &reply)
	for _, k := range reply.Kept {
		fmt.Fprintf(r.errOut, "kill-pane: kept %s (%s)\n", k.PaneID, refusalWords(k.Reason))
	}
	return 0
}

// refusalWords says why the daemon would not end a pane.
func refusalWords(reason string) string {
	switch reason {
	case "leader":
		return "the window's leader"
	case "session-leader":
		return "the session's leader"
	case "held-elsewhere":
		return "another client holds it"
	case "other-session":
		return "it is in another session"
	}
	return reason
}

func (r *tmuxRun) showOptions(o tmuxOpts) int {
	if len(o.rest) == 0 || o.rest[len(o.rest)-1] != "default-shell" {
		return 0
	}
	target, err := r.paneTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	w, err := r.window(target)
	if err != nil {
		return r.fail("%v", err)
	}
	if o.flags['v'] {
		fmt.Fprintln(r.out, w.DefaultShell)
	} else {
		fmt.Fprintf(r.out, "default-shell %s\n", w.DefaultShell)
	}
	return 0
}

func (r *tmuxRun) displayMessage(o tmuxOpts) int {
	if !o.flags['p'] {
		return 0 // a status-line message: there is no status line
	}
	format := o.vals['F']
	if format == "" && len(o.rest) > 0 {
		format = strings.Join(o.rest, " ")
	}
	return r.printFormat(format, "", o.vals['t'])
}

func (r *tmuxRun) listPanes(o tmuxOpts) int {
	target, err := r.paneTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	w, err := r.window(target)
	if err != nil {
		return r.fail("%v", err)
	}
	format := o.vals['F']
	if format == "" {
		format = "#{pane_index}: [#{pane_width}x#{pane_height}] #{pane_id}#{?pane_active, (active),}"
	}
	for i := range w.Panes {
		fmt.Fprintln(r.out, expandFormat(format, r.paneVars(w, &w.Panes[i])))
	}
	return 0
}

func (r *tmuxRun) sendKeys(o tmuxOpts) int {
	if o.flags['X'] {
		return r.fail("send-keys -X: BeagleTerm's tmux has no copy mode")
	}
	target, err := r.paneTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	var data strings.Builder
	for _, k := range o.rest {
		switch {
		case o.flags['H']:
			b, err := hex.DecodeString(k)
			if err != nil || len(b) != 1 {
				return r.fail("invalid key: %s", k)
			}
			data.Write(b)
		case o.flags['l']:
			data.WriteString(k)
		default:
			if s, ok := tmuxKey(k); ok {
				data.WriteString(s)
			} else {
				data.WriteString(k)
			}
		}
	}
	text := data.String()
	if n, err := strconv.Atoi(o.vals['N']); err == nil && n > 1 {
		text = strings.Repeat(text, n)
	}
	if text == "" {
		return 0
	}
	processID, err := r.processOf(target)
	if err != nil {
		return r.fail("%v", err)
	}
	// The wire carries base64 (term.go's sendInput): process.input decodes it, so control bytes
	// (Enter is \r, C-c is \x03) survive JSON.
	params := map[string]any{"processId": processID, "data": base64.StdEncoding.EncodeToString([]byte(text))}
	// The daemon decides who may type here: a pane of the caller's own session (or report-to link)
	// whoever holds it, otherwise only what nobody else holds. This used to retry a refusal naming the
	// holder id the refusal printed, which forced past any agent's hold, teammate or not.
	reply, err := r.call("process.input", params)
	if err != nil {
		return r.fail("%v", err)
	}
	if note := droppedKeysNote(reply); note != "" {
		fmt.Fprintf(r.errOut, "send-keys: %s\n", note)
	}
	return 0
}

func (r *tmuxRun) capturePane(o tmuxOpts) int {
	target, err := r.paneTarget(o.vals['t'])
	if err != nil {
		return r.fail("%v", err)
	}
	processID, err := r.processOf(target)
	if err != nil {
		return r.fail("%v", err)
	}
	reply, err := r.call("process.preview", map[string]any{"processIds": []string{processID}})
	if err != nil {
		return r.fail("%v", err)
	}
	text, ok := screenText(reply, processID)
	if !ok {
		return r.fail("can't capture pane: %s", target)
	}
	if !o.flags['p'] {
		return 0 // to a paste buffer, which nothing here reads
	}
	if text != "" {
		fmt.Fprintln(r.out, text)
	}
	return 0
}

// processOf is the daemon process behind a pane target.
func (r *tmuxRun) processOf(target string) (string, error) {
	w, err := r.window(target)
	if err != nil {
		return "", err
	}
	if p := w.focusRow(); p != nil {
		return p.ProcessID, nil
	}
	return "", fmt.Errorf("can't find pane: %s", target)
}

// tmuxKey translates a tmux key name (case-insensitive, with C- / M- / S- prefixes) to bytes.
func tmuxKey(name string) (string, bool) {
	if len(name) <= 1 {
		return "", false
	}
	n := strings.ToLower(name)
	if s, ok := tmuxNamedKeys[n]; ok {
		return s, true
	}
	switch {
	case strings.HasPrefix(n, "m-") && len(name) > 2:
		if s, ok := tmuxKey(name[2:]); ok {
			return "\x1b" + s, true
		}
		return "\x1b" + name[2:], true
	case strings.HasPrefix(n, "c-") && len(n) == 3:
		c := n[2]
		switch {
		case c >= 'a' && c <= 'z':
			return string([]byte{c & 0x1f}), true
		case c == ' ' || c == '@' || c == '2':
			return "\x00", true
		case c >= '[' && c <= '_':
			return string([]byte{c & 0x1f}), true
		case c == '?':
			return "\x7f", true
		}
	case n == "c-space":
		return "\x00", true
	}
	return "", false
}

var tmuxNamedKeys = map[string]string{
	"enter": "\r", "escape": "\x1b", "tab": "\t", "btab": "\x1b[Z", "space": " ", "bspace": "\x7f",
	"up": "\x1b[A", "down": "\x1b[B", "right": "\x1b[C", "left": "\x1b[D", "home": "\x1b[H", "end": "\x1b[F",
	"pageup": "\x1b[5~", "pgup": "\x1b[5~", "ppage": "\x1b[5~", "pagedown": "\x1b[6~", "pgdn": "\x1b[6~",
	"npage": "\x1b[6~", "dc": "\x1b[3~", "delete": "\x1b[3~", "ic": "\x1b[2~", "insert": "\x1b[2~",
	"f1": "\x1bOP", "f2": "\x1bOQ", "f3": "\x1bOR", "f4": "\x1bOS", "f5": "\x1b[15~", "f6": "\x1b[17~",
	"f7": "\x1b[18~", "f8": "\x1b[19~", "f9": "\x1b[20~", "f10": "\x1b[21~", "f11": "\x1b[23~", "f12": "\x1b[24~",
	"kpenter": "\r",
}

// ---- the real tmux ------------------------------------------------------------------------------

// realTmux runs the next tmux on PATH that is not this shim, with TMUX unset so it starts or attaches
// a real server instead of reading ours. socket is the -L / -S that sent it here, if one did.
func realTmux(args []string, socket string) int {
	self, _ := os.Executable()
	selfDir := filepath.Dir(self)
	name := "tmux"
	if runtime.GOOS == "windows" {
		name = "tmux.exe"
	}
	var found string
	for _, dir := range filepath.SplitList(os.Getenv("PATH")) {
		if dir == "" || sameDir(dir, selfDir) {
			continue
		}
		cand := filepath.Join(dir, name)
		if st, err := os.Stat(cand); err == nil && !st.IsDir() {
			found = cand
			break
		}
	}
	if found == "" && socket != "" {
		fmt.Fprintf(os.Stderr, "tmux: %s names a tmux server of its own, and no real tmux is installed to serve it.\n"+
			"BeagleTerm's tmux answers only for BeagleTerm's panes, so it refuses rather than act on them;\n"+
			"run the command without %s to drive BeagleTerm's panes.\n", socket, socket)
		return 1
	}
	if found == "" {
		fmt.Fprintln(os.Stderr, "tmux: this is BeagleTerm's tmux, which answers programs that drive panes (split-window, send-keys,\n"+
			"capture-pane, list-panes, kill-pane, display-message). No real tmux is installed to start a session with.\n"+
			"Turn it off for a session with BEAGLE_FAKE_TMUX=off.")
		return 1
	}
	cmd := exec.Command(found, args...)
	cmd.Stdin, cmd.Stdout, cmd.Stderr = os.Stdin, os.Stdout, os.Stderr
	for _, kv := range os.Environ() {
		if !strings.HasPrefix(kv, "TMUX=") && !strings.HasPrefix(kv, "TMUX_PANE=") {
			cmd.Env = append(cmd.Env, kv)
		}
	}
	if err := cmd.Run(); err != nil {
		var exit *exec.ExitError
		if errors.As(err, &exit) {
			return exit.ExitCode()
		}
		fmt.Fprintf(os.Stderr, "tmux: %v\n", err)
		return 1
	}
	return 0
}

func sameDir(a, b string) bool {
	ca, errA := filepath.Abs(a)
	cb, errB := filepath.Abs(b)
	if errA != nil || errB != nil {
		return false
	}
	if runtime.GOOS == "windows" {
		return strings.EqualFold(filepath.Clean(ca), filepath.Clean(cb))
	}
	return filepath.Clean(ca) == filepath.Clean(cb)
}
