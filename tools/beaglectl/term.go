package main

import (
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strings"
	"time"
)

// cmdTerm implements `beaglectl term list|read|send|key|wait|kill`: the verbs an agent (or a script)
// needs to drive the terminals a session-server daemon owns. They talk to the daemon, so they work with
// the GUI closed, on any host (--host wsl://… | ssh://…), and for terminals another client started.
//
//	list [--needs-input]                       every live terminal and what it is doing
//	read <id>                                  the visible screen, as plain text (--json for the daemon's reply)
//	send <id> <text…> [--enter]                type text (no trailing newline unless --enter);
//	                                           after `--` every word is text, flags included
//	key  <id> <key…>                           press keys: enter esc tab up down ctrl-c …
//	wait <id> --until <state> [--timeout S]    block until needs-input | working | idle | exited
//	kill <id> [--force <clientId>]             end it
//	rename <id> <name…>                        name the tab (the window's own label; needs the GUI running)
//	split [<id>] [--off]                       show <id> beside the foreground terminal (--off closes the split; needs the GUI)
//
// Ids are the processId values `term list` prints. Output is JSON unless a command says otherwise, and
// the exit status carries the outcome (see the exit* constants), so a script need not parse anything.
func cmdTerm(args []string) {
	if len(args) == 0 {
		fatal("term requires a subcommand\nUsage: beaglectl term list|read|send|key|wait|kill [<id>] [--host URI]")
	}
	sub, rest := args[0], args[1:]
	if sub == "rename" || sub == "split" {
		cmdTermWindow(sub, rest)
		return
	}
	host, remaining, literal, pretty := termArgs(rest)
	asJSON := hasFlag(remaining, "--json")
	remaining = dropFlag(remaining, "--json")

	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()

	switch sub {
	case "list":
		result, err := client.Call("process.listActivity", map[string]any{"needsInput": hasFlag(remaining, "--needs-input")})
		if err != nil {
			fatal(err.Error())
		}
		outputJSON(json.RawMessage(result), pretty)

	case "read":
		id := needID(sub, remaining)
		reply, err := client.Call("process.preview", map[string]any{"processIds": []string{id}})
		if err != nil {
			fatal(err.Error())
		}
		text, ok := screenText(reply, id)
		if !ok {
			fmt.Fprintf(os.Stderr, "beaglectl: no screen for %s (unknown, exited, or it draws nothing)\n", id)
			os.Exit(exitNotFound)
		}
		if asJSON {
			outputJSON(json.RawMessage(reply), pretty)
			return
		}
		fmt.Println(text)

	case "send":
		id := needID(sub, remaining)
		force, text := termSendText(remaining[1:], literal)
		if text == "" {
			fatal("term send needs text to type (and/or --enter)")
		}
		termInput(client, id, text, force)

	case "key":
		id := needID(sub, remaining)
		force, keys := takeStringFlag(remaining[1:], "--force")
		if len(keys) == 0 {
			fatal("term key needs at least one key, e.g. enter, esc, tab, up, ctrl-c")
		}
		var data strings.Builder
		for _, k := range keys {
			b, ok := keyData(k)
			if !ok {
				fatal(fmt.Sprintf("unknown key %q (try enter, esc, tab, space, backspace, up, down, left, right, home, end, pgup, pgdn, delete, ctrl-<letter>)", k))
			}
			data.WriteString(b)
		}
		termInput(client, id, data.String(), force)

	case "wait":
		id := needID(sub, remaining)
		timeoutSec, _, rest2 := takeOpFlags(remaining[1:])
		until, rest2 := takeStringFlag(rest2, "--until")
		if until == "" {
			fatal("term wait needs --until needs-input|working|idle|exited")
		}
		row, code, err := termWait(client, id, until, timeoutSec, hasFlag(rest2, "--after-change"), 500*time.Millisecond)
		if err != nil {
			fatal(err.Error())
		}
		if row != nil {
			outputJSON(row, pretty)
		}
		os.Exit(code)

	case "kill":
		id := needID(sub, remaining)
		force, _ := takeStringFlag(remaining[1:], "--force")
		params := map[string]any{"processId": id}
		if force != "" {
			params["force"] = force
		}
		result, err := client.Call("process.kill", params)
		if err != nil {
			refusedOrFatal(err, "term kill "+id, force)
		}
		outputJSON(json.RawMessage(result), pretty)

	default:
		fatal(fmt.Sprintf("unknown term subcommand %q", sub))
	}
}

// termArgs splits a term command's arguments at the first `--`: flags (--host, --pretty, --session,
// --json, --enter, --force …) are read only before it, and what follows is returned untouched as
// literal text for `send`. takeHostFlag and parseFlagsAndArgs used to run over the whole line, so
// `term send p1 -- echo --host x --pretty` typed "echo" and connected to host x.
func termArgs(args []string) (host string, flags, literal []string, pretty bool) {
	for i, a := range args {
		if a == "--" {
			literal = append([]string{}, args[i+1:]...)
			args = args[:i]
			break
		}
	}
	host, rest := takeHostFlag(args)
	flags, pretty, _ = parseFlagsAndArgs(rest)
	return host, flags, literal, pretty
}

// termSendText is the text `term send` types: the words before `--` (less --force and --enter) and
// every word after it verbatim, then Enter when --enter was given.
func termSendText(words, literal []string) (force, text string) {
	force, words = takeStringFlag(words, "--force")
	enter := hasFlag(words, "--enter")
	text = strings.Join(append(dropFlag(words, "--enter"), literal...), " ")
	if enter {
		text += "\r"
	}
	return force, text
}

func needID(sub string, remaining []string) string {
	if len(remaining) == 0 || strings.HasPrefix(remaining[0], "--") {
		fatal(fmt.Sprintf("term %s requires a terminal id (see: beaglectl term list)", sub))
	}
	return remaining[0]
}

// termInput types data into a terminal. The wire carries base64, so control bytes survive JSON.
func termInput(c *Client, id, data, force string) {
	result, err := sendInput(c, id, data, force)
	if err != nil {
		refusedOrFatal(err, "term send "+id, force)
	}
	outputJSON(json.RawMessage(result), false)
}

// sendInput is termInput without the exit: the MCP server shares it.
func sendInput(c *Client, id, data, force string) (json.RawMessage, error) {
	params := map[string]any{"processId": id, "data": base64.StdEncoding.EncodeToString([]byte(data))}
	if force != "" {
		params["force"] = force
	}
	return c.Call("process.input", params)
}

// refusedOrFatal reports a refusal by the daemon's ownership guard with the way past it, or any other
// error plainly. The override is a decision, so the message names who holds the terminal.
func refusedOrFatal(err error, what, force string) {
	text, code := refusalText(err, force, func(holder string) string { return "beaglectl " + what + " --force " + holder })
	fmt.Fprintf(os.Stderr, "beaglectl: %s\n", text)
	os.Exit(code)
}

// screenText extracts one terminal's visible screen from a process.preview reply, trailing blank rows
// trimmed. `screen.lines` is the visible panel; `lines` (the tail) is the fallback for older daemons.
func screenText(reply json.RawMessage, id string) (string, bool) {
	var r struct {
		Previews map[string]struct {
			Lines  []string `json:"lines"`
			Screen *struct {
				Lines []string `json:"lines"`
			} `json:"screen"`
		} `json:"previews"`
	}
	if json.Unmarshal(reply, &r) != nil {
		return "", false
	}
	p, ok := r.Previews[id]
	if !ok {
		return "", false
	}
	lines := p.Lines
	if p.Screen != nil && len(p.Screen.Lines) > 0 {
		lines = p.Screen.Lines
	}
	for len(lines) > 0 && strings.TrimSpace(lines[len(lines)-1]) == "" {
		lines = lines[:len(lines)-1]
	}
	for i := range lines {
		lines[i] = strings.TrimRight(lines[i], " ")
	}
	return strings.Join(lines, "\n"), true
}

type activityRow struct {
	ProcessID  string `json:"processId"`
	State      string `json:"state"`
	LastOutput string `json:"lastOutputAt"`
}

// stateAliases lets a caller use the words other agent terminals use. The daemon's own vocabulary is
// needs-input / working / idle (/ unknown).
var stateAliases = map[string]string{"blocked": "needs-input", "waiting": "needs-input", "done": "idle", "ready": "idle"}

// termWait polls process.listActivity until the terminal reaches `until`. It returns the terminal's
// activity row (nil for "exited") and the exit status: 0 reached, exitTimedOut, or exitNotFound when the
// terminal was never there to wait on. The daemon lists only live terminals, so absence is "exited"; that
// is also why waiting for any other state on an absent id is "not found" rather than a hang.
//
// afterChange makes a match count only after the terminal has been seen in a DIFFERENT state first —
// the way to wait for "idle" right after typing a prompt, which would otherwise return at once because
// the terminal is still idle for the instant before it starts working.
func termWait(c *Client, id, until string, timeoutSec float64, afterChange bool, poll time.Duration) (*activityRow, int, error) {
	if a, ok := stateAliases[until]; ok {
		until = a
	}
	switch until {
	case "needs-input", "working", "idle", "exited":
	default:
		return nil, 1, fmt.Errorf("--until must be needs-input, working, idle or exited (blocked/done are accepted for needs-input/idle), got %q", until)
	}
	var deadline time.Time
	if timeoutSec >= 0 {
		deadline = time.Now().Add(time.Duration(timeoutSec * float64(time.Second)))
	}
	seenDifferent := !afterChange
	everSeen := false
	for {
		reply, err := c.Call("process.listActivity", map[string]any{})
		if err != nil {
			return nil, 1, err
		}
		var r struct {
			Processes []activityRow `json:"processes"`
		}
		if err := json.Unmarshal(reply, &r); err != nil {
			return nil, 1, err
		}
		var row *activityRow
		for i := range r.Processes {
			if r.Processes[i].ProcessID == id {
				row = &r.Processes[i]
				break
			}
		}
		switch {
		case row == nil && until == "exited":
			return nil, 0, nil
		case row == nil && !everSeen:
			return nil, exitNotFound, fmt.Errorf("no live terminal %s (unknown or already exited)", id)
		case row == nil:
			// Seen earlier, gone now: it ended before reaching the state asked for.
			return nil, exitNotFound, fmt.Errorf("terminal %s exited while waiting for %s", id, until)
		}
		everSeen = true
		if row.State != until {
			seenDifferent = true
		} else if seenDifferent && until != "exited" {
			return row, 0, nil
		}
		if !deadline.IsZero() && time.Now().After(deadline) {
			return row, exitTimedOut, nil
		}
		time.Sleep(poll)
	}
}

// keyData is the bytes a named key sends. ctrl-<letter> is the control character (ctrl-c = 0x03).
func keyData(name string) (string, bool) {
	n := strings.ToLower(name)
	if s, ok := namedKeys[n]; ok {
		return s, true
	}
	for _, p := range []string{"ctrl-", "ctrl+", "c-", "^"} {
		if strings.HasPrefix(n, p) {
			rest := strings.TrimPrefix(n, p)
			if len(rest) == 1 && rest[0] >= 'a' && rest[0] <= 'z' {
				return string([]byte{rest[0] & 0x1f}), true
			}
		}
	}
	return "", false
}

var namedKeys = map[string]string{
	"enter": "\r", "return": "\r", "tab": "\t", "esc": "\x1b", "escape": "\x1b", "space": " ",
	"backspace": "\x7f", "delete": "\x1b[3~", "up": "\x1b[A", "down": "\x1b[B", "right": "\x1b[C",
	"left": "\x1b[D", "home": "\x1b[H", "end": "\x1b[F", "pgup": "\x1b[5~", "pgdn": "\x1b[6~",
}

// takeStringFlag removes `--name value` / `--name=value` from args and returns the value.
func takeStringFlag(args []string, name string) (string, []string) {
	var val string
	var rest []string
	for i := 0; i < len(args); i++ {
		switch {
		case args[i] == name && i+1 < len(args):
			i++
			val = args[i]
		case strings.HasPrefix(args[i], name+"="):
			val = strings.TrimPrefix(args[i], name+"=")
		default:
			rest = append(rest, args[i])
		}
	}
	return val, rest
}

// dropFlag removes a boolean flag wherever it appears.
func dropFlag(args []string, flag string) []string {
	var rest []string
	for _, a := range args {
		if a != flag {
			rest = append(rest, a)
		}
	}
	return rest
}

// windowCommandPayload builds the `window:command` message the window applies. Names and the split
// are the window's own state, not the daemon's, so these two verbs go to the GUI control socket
// instead of a session server.
func windowCommandPayload(sub string, args []string) (map[string]any, error) {
	off := hasFlag(args, "--off")
	args = dropFlag(args, "--off")
	switch sub {
	case "rename":
		if len(args) < 2 {
			return nil, errors.New("term rename needs <id> and a name")
		}
		return map[string]any{"cmd": "rename", "process": args[0], "name": strings.Join(args[1:], " ")}, nil
	case "report":
		return map[string]any{"cmd": "report"}, nil
	case "split":
		p := map[string]any{"cmd": "split"}
		if off {
			p["off"] = true
		}
		if len(args) > 0 {
			p["process"] = args[0]
		}
		if !off && len(args) == 0 {
			return nil, errors.New("term split needs <id> (or --off to close the split)")
		}
		return p, nil
	}
	return nil, errors.New("unknown window verb " + sub)
}

func cmdTermWindow(sub string, args []string) {
	payload, err := windowCommandPayload(sub, args)
	if err != nil {
		fatal(err.Error())
	}
	client, err := ConnectAndAuth()
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	if _, err := client.Call("send", map[string]any{"type": "window:command", "data": payload}); err != nil {
		fatal(err.Error())
	}
	fmt.Println("ok")
}

// cmdReport implements `beaglectl report`: open the problem-report form in the running window. The
// form is local-first (nothing is sent), so the CLI only brings it up for the person to read and save.
func cmdReport() { cmdTermWindow("report", nil) }
