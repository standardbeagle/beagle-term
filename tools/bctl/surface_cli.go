package main

import (
	"encoding/json"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
)

// bctl surface …: the surface MCP tools as commands, for shell scripts and for agent CLIs
// without MCP (docs/features/surfaces.md).

const surfaceUsage = `bctl surface — show things beside this terminal and collect the user's answer

  bctl surface pin <markdown|->  [--id note] [--title t]      Pin a note above this terminal's output
  bctl surface post <id> --kind <kind> --data <json|-> [--title t] [--placement panel|pinned|overlay|inline]
                                    [--actions <json>] [--terminal <%N|id|name>] [--keep <why>]
                                    Show or replace a surface. Answered, it closes itself unless --keep says why not.
                                    --terminal: the terminal it is about, when that is not this one
  bctl surface ask <id> <markdown|-> [--title t] [--choice id=Label]... [--no-comment] [--wait 600]
                                    [--terminal <%N|id|name>]
                                    Ask and wait: prints the answer; exit 0 answered, 2 dismissed, 124 timeout
  bctl surface wait [<id>] [--wait 600]                        Wait for presses on your surfaces (JSON)
  bctl surface close <id> [--owner <processId>]               Remove one; --owner: a surface left by a
                                    terminal that has exited (anyone may close those)
  bctl surface list                                            Every surface on this host (JSON)
  bctl surface list --archived                                 Closed reviews on this host, newest first (JSON):
                                    asked surfaces the user answered or dismissed, or their asker withdrew
  bctl surface archived <archiveId>                            One closed review, with what it asked (JSON)

Kinds: markdown table chart form list progress frame. "-" reads the text or JSON from stdin.
Your surfaces are your terminal's: the daemon knows it from BEAGLE_PROCESS_TOKEN (outside a BeagleTerm
terminal you have none). Every command takes --host and --json.`

const exitDismissed = 2

func init() {
	declareTargets("surface", map[string]int{"post": 1, "ask": 1, "wait": 1, "close": 1, "archived": 1}, "--id", "--owner")
}

func cmdSurface(args []string) {
	if len(args) == 0 || args[0] == "--help" || args[0] == "-h" || args[0] == "help" {
		fmt.Fprintln(os.Stderr, surfaceUsage)
		if len(args) == 0 {
			os.Exit(1)
		}
		return
	}
	host, rest := takeHostFlag(args[1:])
	asJSON := hasFlag(rest, "--json")
	rest = dropFlag(rest, "--json")
	c, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer c.Close()
	f := followReplace(c, func() (*Client, error) { return connectForOp(host) })
	defer f.Close()
	os.Exit(runSurface(f, args[0], rest, asJSON, readStdin, os.Stdout, os.Stderr))
}

// takeAllFlag removes every "--name value" and returns the values in order.
func takeAllFlag(args []string, name string) ([]string, []string) {
	var values, rest []string
	for i := 0; i < len(args); i++ {
		if args[i] == name && i+1 < len(args) {
			values = append(values, args[i+1])
			i++
			continue
		}
		if v, ok := strings.CutPrefix(args[i], name+"="); ok {
			values = append(values, v)
			continue
		}
		rest = append(rest, args[i])
	}
	return values, rest
}

func runSurface(c caller, sub string, args []string, asJSON bool, stdin func() (string, error), out, errOut io.Writer) int {
	fail := func(format string, a ...any) int {
		return failSaid(errOut, "bctl: ", format, a...)
	}
	// --as is a claim the daemon checks against the terminal's token; it is not needed and decides nothing.
	self, args := takeStringFlag(args, "--as")
	text := func(v string) (string, error) {
		if v == "-" {
			return stdin()
		}
		return v, nil
	}
	call := func(method string, params map[string]any) (json.RawMessage, int) {
		raw, err := c.Call(method, params)
		if err != nil {
			return nil, fail("%s", msgRefusalText(err))
		}
		return raw, 0
	}
	waitFlag := func(rest []string, def float64) (float64, []string, error) {
		w, rest := takeStringFlag(rest, "--wait")
		if w == "" {
			return def, rest, nil
		}
		secs, err := strconv.ParseFloat(w, 64)
		if err != nil || secs < 0 || secs > 600 {
			return 0, rest, fmt.Errorf("--wait must be 0-600 seconds, not %q", w)
		}
		return secs, rest, nil
	}

	switch sub {
	case "list", "ls":
		method := "surface.list"
		if hasFlag(args, "--archived") {
			// Closed review panels on this host, newest first: what was asked and what became of it.
			method = "surface.archiveList"
		}
		raw, code := call(method, map[string]any{})
		if code != 0 {
			return code
		}
		fmt.Fprintln(out, string(raw))
		return 0

	case "archived":
		if len(args) != 1 {
			return fail("usage: bctl surface archived <archiveId>")
		}
		raw, code := call("surface.archiveGet", map[string]any{"archiveId": args[0]})
		if code != 0 {
			return code
		}
		fmt.Fprintln(out, string(raw))
		return 0

	case "pin":
		id, rest := takeStringFlag(args, "--id")
		title, rest := takeStringFlag(rest, "--title")
		if len(rest) != 1 {
			return fail("usage: bctl surface pin <markdown|-> [--id note] [--title t]")
		}
		md, err := text(rest[0])
		if err != nil {
			return fail("%v", err)
		}
		if id == "" {
			id = "note"
		}
		params := map[string]any{"as": self, "id": id, "carrier": "rpc", "kind": "markdown", "placement": "pinned",
			"data": map[string]any{"markdown": md}}
		if title != "" {
			params["title"] = title
		}
		raw, code := call("surface.post", params)
		if code == 0 && asJSON {
			fmt.Fprintln(out, string(raw))
		}
		return code

	case "post":
		kind, rest := takeStringFlag(args, "--kind")
		dataArg, rest := takeStringFlag(rest, "--data")
		title, rest := takeStringFlag(rest, "--title")
		placement, rest := takeStringFlag(rest, "--placement")
		actionsArg, rest := takeStringFlag(rest, "--actions")
		terminal, rest := takeStringFlag(rest, "--terminal")
		keep, rest := takeStringFlag(rest, "--keep")
		if len(rest) != 1 || kind == "" || dataArg == "" {
			return fail("usage: bctl surface post <id> --kind <kind> --data <json|->")
		}
		dataText, err := text(dataArg)
		if err != nil {
			return fail("%v", err)
		}
		var data any
		if err := json.Unmarshal([]byte(dataText), &data); err != nil {
			return fail("--data must be JSON: %v", err)
		}
		params := map[string]any{"as": self, "id": rest[0], "carrier": "rpc", "kind": kind, "data": data}
		if title != "" {
			params["title"] = title
		}
		if placement != "" {
			params["placement"] = placement
		}
		if terminal != "" {
			params["terminal"] = terminal
		}
		if keep != "" {
			params["keep"] = keep
		}
		if actionsArg != "" {
			var actions any
			if err := json.Unmarshal([]byte(actionsArg), &actions); err != nil {
				return fail("--actions must be JSON: %v", err)
			}
			params["actions"] = actions
		}
		raw, code := call("surface.post", params)
		if code == 0 && terminalNotTaken(params, raw) {
			fmt.Fprintln(errOut, "bctl: "+terminalTooOld)
		}
		if code == 0 && asJSON {
			fmt.Fprintln(out, string(raw))
		}
		return code

	case "ask":
		title, rest := takeStringFlag(args, "--title")
		terminal, rest := takeStringFlag(rest, "--terminal")
		choices, rest := takeAllFlag(rest, "--choice")
		comment := hasFlag(rest, "--comment")
		rest = dropFlag(rest, "--comment")
		noComment := hasFlag(rest, "--no-comment")
		rest = dropFlag(rest, "--no-comment")
		if comment && noComment {
			return fail("--comment and --no-comment say opposite things")
		}
		wait, rest, err := waitFlag(rest, 600)
		if err != nil {
			return fail("%v", err)
		}
		if len(rest) != 2 {
			return fail("usage: bctl surface ask <id> <markdown|-> [--choice id=Label]... [--no-comment]")
		}
		md, err := text(rest[1])
		if err != nil {
			return fail("%v", err)
		}
		actions := defaultAskActions
		if len(choices) > 0 {
			actions = nil
			for i, ch := range choices {
				id, label, ok := strings.Cut(ch, "=")
				if !ok {
					label = id
				}
				a := map[string]any{"id": id, "label": label}
				if i == 0 {
					a["style"] = "primary"
				}
				actions = append(actions, a)
			}
		}
		params := map[string]any{"as": self, "id": rest[0], "carrier": "rpc", "actions": actions}
		if title != "" {
			params["title"] = title
		}
		if terminal != "" {
			params["terminal"] = terminal
		}
		params["kind"] = "markdown"
		params["data"] = map[string]any{"markdown": md}
		if !noComment {
			withOwnWords(params)
		}
		answer, err := askSurface(c, self, rest[0], params, wait)
		if err != nil {
			return fail("%v", err)
		}
		var a struct {
			Answer  string          `json:"answer"`
			Values  json.RawMessage `json:"values"`
			Earlier []struct {
				Answer string `json:"answer"`
				Values struct {
					Comment string `json:"comment"`
				} `json:"values"`
			} `json:"earlier"`
		}
		_ = json.Unmarshal([]byte(answer), &a)
		for _, e := range a.Earlier {
			fmt.Fprintf(errOut, "bctl: an earlier %q question was answered %q and nobody had read it\n", rest[0], e.Answer)
			if e.Values.Comment != "" {
				fmt.Fprintf(errOut, "earlier comment: %s\n", e.Values.Comment)
			}
		}
		if asJSON {
			fmt.Fprintln(out, answer)
		} else {
			fmt.Fprintln(out, a.Answer)
			var v struct {
				Comment string `json:"comment"`
			}
			if len(a.Values) > 0 && json.Unmarshal(a.Values, &v) == nil && v.Comment != "" {
				// A script compares stdout with the choices it named: the words go there only where it asked for them,
				// or where they are the whole answer.
				if comment || a.Answer == ownWordsAlone {
					fmt.Fprintln(out, v.Comment)
				} else {
					fmt.Fprintf(errOut, "comment: %s\n", v.Comment)
				}
			}
		}
		switch a.Answer {
		case "timeout":
			return exitTimedOut
		case "dismissed":
			return exitDismissed
		}
		return 0

	case "wait":
		wait, rest, err := waitFlag(args, 600)
		if err != nil {
			return fail("%v", err)
		}
		if len(rest) > 1 {
			return fail("usage: bctl surface wait [<id>] [--wait s]")
		}
		params := map[string]any{"as": self, "waitMs": int(wait * 1000)}
		if len(rest) == 1 {
			params["surfaceId"] = rest[0]
		}
		got, err := waitSurfaceEvents(c, params)
		if err != nil {
			return fail("%v", err)
		}
		fmt.Fprintln(out, string(got.raw))
		got.ackAll()
		var reply struct {
			Events []json.RawMessage `json:"events"`
		}
		if json.Unmarshal(got.raw, &reply) == nil && len(reply.Events) == 0 {
			return exitTimedOut
		}
		return 0

	case "close":
		owner, args := takeStringFlag(args, "--owner")
		if len(args) != 1 {
			return fail("usage: bctl surface close <id> [--owner <processId>]")
		}
		if owner != "" {
			// A gone owner's surface: nobody is left to close it, so the daemon lets anyone. It refuses
			// while the owner still runs; then only that terminal (or the user in the window) may.
			_, code := call("surface.close", map[string]any{"ownerProcessId": owner, "id": args[0]})
			return code
		}
		_, code := call("surface.close", map[string]any{"as": self, "id": args[0]})
		return code
	}
	return fail("unknown surface command %q (bctl surface --help)", sub)
}
