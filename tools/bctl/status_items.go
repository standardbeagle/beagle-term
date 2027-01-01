package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"strconv"
	"strings"
)

// Status-bar items (docs/features/status-items.md): a program in a BeagleTerm terminal — on any host — puts one short
// line on the window's status bar, and replaces it in place as often as it likes (a watch loop every few seconds). The
// item is the terminal's own (the daemon knows the terminal from BEAGLE_PROCESS_TOKEN) and goes when the terminal ends
// or clears it. The daemon holds the items; the window renders them.

const statusItemsUsage = `Usage:
  bctl status                       Terminal status (cwd, git, running state) — unchanged
  bctl status set <key> <text> [--title <tooltip>] [--tone ok|warn|bad|info] [--click <command>]
        Put (or replace in place) this terminal's status-bar item <key>: one short line, cut at 80 characters
        (the bar shows the whole text in the tooltip when it has to shorten it). Clicking the item runs
        --click's command in a new terminal on this host; without --click, it brings this terminal forward.
        Prints the item as JSON with --json.
        Rich parts (when bctl capabilities reports status.items.rich; an older window shows <text> alone):
          --icon <glyph>       one symbol or emoji before the text
          --short <text>       what the bar shows when it is short of room (24 characters)
          --long <text>        what it shows when it has room to spare (160 characters)
          --meter <v>[/<max>]  a small bar, v out of max (max defaults to 1)
          --rich <json|@file|->  any of {icon, short, long, meter, segments, tooltip} as one JSON object;
                               segments: [{text, tone?, title?, click?, icon?, meter?}] (at most 6), each with its own
                               tooltip and click; tooltip: [{heading?, rows?: [{label, value?, tone?, meter?}], note?}]
                               shown as a formatted card instead of the plain --title. A flag wins over --rich.
  bctl status clear <key>           Remove this terminal's item <key>.
  bctl status list [--json]         Every status-bar item on this host: its key, text, tone and owner.
  <key> is 1-64 letters, digits or . _ : - . An item belongs to the terminal that set it and goes when it ends;
  a terminal holds at most 8. All take --host wsl://[Distro] | ssh://[user@]host[:port] (or BEAGLE_HOST) for list.`

// statusItemsSubcommand reports whether args name one of the status-item subcommands (anything else is the
// terminal-status call `bctl status` always was).
func statusItemsSubcommand(args []string) bool {
	if len(args) == 0 {
		return false
	}
	switch args[0] {
	case "set", "clear", "list", "help", "--help", "-h":
		return true
	}
	return false
}

func init() { callerTokenMethods = append(callerTokenMethods, "status.") }

func cmdStatusItems(args []string) {
	sub, rest := args[0], args[1:]
	if sub == "help" || sub == "--help" || sub == "-h" {
		fmt.Println(statusItemsUsage)
		return
	}
	host, rest := takeHostFlag(rest)
	req, err := parseStatusItemsArgs(sub, rest)
	if err != nil {
		fatal(err.Error() + "\n" + statusItemsUsage)
	}
	client, err := connectForOp(host)
	if err != nil {
		fatal(err.Error())
	}
	defer client.Close()
	os.Exit(runStatusItems(client, req, os.Stdout, os.Stderr))
}

// statusItemsRequest is one parsed `bctl status set|clear|list`.
type statusItemsRequest struct {
	method string
	params map[string]any
	json   bool
	pretty bool
}

// parseStatusItemsArgs reads a status subcommand's words and flags into the daemon request it makes.
func parseStatusItemsArgs(sub string, args []string) (statusItemsRequest, error) {
	req := statusItemsRequest{params: map[string]any{}}
	var words []string
	flags := map[string]string{}
	for i := 0; i < len(args); i++ {
		a := args[i]
		switch {
		case a == "--":
			words = append(words, args[i+1:]...)
			i = len(args)
		case a == "--json":
			req.json = true
		case a == "--pretty":
			req.json, req.pretty = true, true
		case strings.HasPrefix(a, "--") && strings.Contains(a, "="):
			k, v, _ := strings.Cut(strings.TrimPrefix(a, "--"), "=")
			flags[k] = v
		case statusSetFlags[strings.TrimPrefix(a, "--")]:
			if i+1 >= len(args) {
				return req, fmt.Errorf("%s needs a value", a)
			}
			flags[strings.TrimPrefix(a, "--")] = args[i+1]
			i++
		case strings.HasPrefix(a, "--"):
			return req, fmt.Errorf("unknown flag %s", a)
		default:
			words = append(words, a)
		}
	}
	for k := range flags {
		if !statusSetFlags[k] || sub != "set" {
			return req, fmt.Errorf("unknown flag --%s for status %s", k, sub)
		}
	}
	switch sub {
	case "set":
		if len(words) < 2 {
			return req, errors.New("status set needs a key and a text")
		}
		req.method = "status.set"
		req.params["key"] = words[0]
		// Unquoted words are one text, as `echo` would print them.
		req.params["text"] = strings.Join(words[1:], " ")
		for _, k := range []string{"title", "tone", "click"} {
			if v, ok := flags[k]; ok {
				req.params[k] = v
			}
		}
		if t, ok := flags["tone"]; ok && t != "ok" && t != "warn" && t != "bad" && t != "info" {
			return req, fmt.Errorf("--tone must be ok, warn, bad or info, got %q", t)
		}
		if err := addRichParts(req.params, flags); err != nil {
			return req, err
		}
	case "clear":
		if len(words) != 1 {
			return req, errors.New("status clear needs exactly one key")
		}
		req.method = "status.clear"
		req.params["key"] = words[0]
	case "list":
		if len(words) != 0 {
			return req, errors.New("status list takes no words")
		}
		req.method = "status.list"
	default:
		return req, fmt.Errorf("unknown status subcommand %q", sub)
	}
	return req, nil
}

// statusSetFlags are the flags `status set` takes (each also as --flag=value).
var statusSetFlags = map[string]bool{"title": true, "tone": true, "click": true, "icon": true, "short": true, "long": true, "meter": true, "rich": true}

// statusRichParts are the parts of a rich item (docs/features/status-items.md, "Rich items"), as status.set names them.
var statusRichParts = []string{"icon", "short", "long", "meter", "segments", "tooltip"}

// addRichParts puts --rich's object and then the rich flags (which win) into a status.set request. The daemon checks
// and bounds every part; this only refuses what it cannot read.
func addRichParts(params map[string]any, flags map[string]string) error {
	if raw, ok := flags["rich"]; ok {
		data := []byte(raw)
		switch {
		case raw == "-":
			b, err := io.ReadAll(io.LimitReader(os.Stdin, 1<<20))
			if err != nil {
				return fmt.Errorf("--rich -: %v", err)
			}
			data = b
		case strings.HasPrefix(raw, "@"):
			b, err := os.ReadFile(raw[1:])
			if err != nil {
				return fmt.Errorf("--rich %s: %v", raw, err)
			}
			data = b
		}
		var obj map[string]any
		if err := json.Unmarshal(data, &obj); err != nil || obj == nil {
			return errors.New("--rich must be a JSON object of icon, short, long, meter, segments and tooltip")
		}
		for k, v := range obj {
			if !contains(statusRichParts, k) {
				return fmt.Errorf("--rich has %q; it takes icon, short, long, meter, segments and tooltip", k)
			}
			params[k] = v
		}
	}
	for _, k := range []string{"icon", "short", "long"} {
		if v, ok := flags[k]; ok {
			params[k] = v
		}
	}
	if v, ok := flags["meter"]; ok {
		m, err := parseMeter(v)
		if err != nil {
			return err
		}
		params["meter"] = m
	}
	return nil
}

// parseMeter reads --meter's "v" or "v/max".
func parseMeter(s string) (map[string]any, error) {
	value, maxText, hasMax := strings.Cut(s, "/")
	v, err := strconv.ParseFloat(strings.TrimSpace(value), 64)
	limit := 1.0
	if err == nil && hasMax {
		limit, err = strconv.ParseFloat(strings.TrimSpace(maxText), 64)
	}
	if err != nil || limit <= 0 {
		return nil, fmt.Errorf("--meter must be <value> or <value>/<max> with max > 0, got %q", s)
	}
	return map[string]any{"value": v, "max": limit}, nil
}

// statusSetParams is the status.set request an MCP call makes: the plain fields that are set, and every rich part
// the agent gave, passed through for the daemon to check.
func statusSetParams(a map[string]any) map[string]any {
	params := map[string]any{"key": strArg(a, "key"), "text": strArg(a, "text")}
	for _, k := range []string{"title", "tone", "click"} {
		if v := strArg(a, k); v != "" {
			params[k] = v
		}
	}
	for _, k := range statusRichParts {
		if v, ok := a[k]; ok && v != nil && v != "" {
			params[k] = v
		}
	}
	return params
}

// statusItem is one item as the daemon lists it.
type statusItem struct {
	ID             string `json:"id"`
	Source         string `json:"source"`
	Key            string `json:"key"`
	Label          string `json:"label"`
	Text           string `json:"text"`
	Title          string `json:"title"`
	Tone           string `json:"tone"`
	Click          string `json:"click"`
	ClickAction    string `json:"clickAction"`
	OwnerProcessID string `json:"ownerProcessId"`
	Running        bool   `json:"running"`
}

// runStatusItems sends the request and prints its answer; the exit code.
func runStatusItems(c caller, req statusItemsRequest, out, errOut io.Writer) int {
	result, err := c.Call(req.method, req.params)
	if err != nil {
		fmt.Fprintf(errOut, "bctl: %s\n", statusRefusalText(err))
		return 1
	}
	if req.json {
		var v any
		_ = json.Unmarshal(result, &v)
		var data []byte
		if req.pretty {
			data, _ = json.MarshalIndent(v, "", "  ")
		} else {
			data, _ = json.Marshal(v)
		}
		fmt.Fprintln(out, string(data))
		return 0
	}
	switch req.method {
	case "status.set":
		var r struct {
			Text      string `json:"text"`
			Truncated bool   `json:"truncated"`
		}
		_ = json.Unmarshal(result, &r)
		if r.Truncated {
			fmt.Fprintf(errOut, "bctl: the text was shortened to %q\n", r.Text)
		}
	case "status.clear":
		var r struct {
			Cleared bool `json:"cleared"`
		}
		_ = json.Unmarshal(result, &r)
		if !r.Cleared {
			fmt.Fprintf(errOut, "bctl: this terminal has no status item %q\n", req.params["key"])
		}
	case "status.list":
		var r struct {
			Items []statusItem `json:"items"`
		}
		_ = json.Unmarshal(result, &r)
		fmt.Fprint(out, formatStatusItems(r.Items))
	}
	return 0
}

// formatStatusItems is `status list`'s table: one line per item.
func formatStatusItems(items []statusItem) string {
	if len(items) == 0 {
		return "No status-bar items on this host.\n"
	}
	var b strings.Builder
	for _, it := range items {
		name := it.Key
		if it.Label != "" {
			name = it.Label
		}
		text := it.Text
		if it.Label != "" && text != "" {
			text = it.Label + ": " + text
		} else if text == "" {
			text = it.Label
		}
		owner := "configured"
		if it.Source == "pushed" {
			owner = "terminal " + shortID(it.OwnerProcessID)
		}
		tone := ""
		if it.Tone != "" {
			tone = " [" + it.Tone + "]"
		}
		fmt.Fprintf(&b, "%-20s %s%s  (%s)\n", name, text, tone, owner)
	}
	return b.String()
}

func statusRefusalText(err error) string {
	var rpc *RPCError
	if !errors.As(err, &rpc) {
		return err.Error()
	}
	msg := rpc.Message
	if rpc.Reason() == "no-identity" {
		msg += " (status items belong to a terminal BeagleTerm started: BEAGLE_PROCESS_TOKEN is not set or not this host's)"
	}
	if rpc.Code == -32601 {
		msg = "this host's BeagleTerm session server does not show status-bar items yet (update BeagleTerm)"
	}
	return msg
}

// statusMCPTools are an agent's status-bar items: the same three acts as the CLI.
func statusMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name:        "status_set",
			Annotations: toTheUser,
			Description: "Put one short line on the user's BeagleTerm status bar (or replace it in place — call it again with the same " +
				"key to update it, e.g. every few seconds). The item is this terminal's and goes when the terminal ends or status_clear " +
				"removes it. text is cut at 80 characters; title is the tooltip; tone colours it; click is a command run in a new " +
				"terminal on this host when the user clicks it (without it, a click brings this terminal forward).",
			InputSchema: schema(map[string]map[string]any{
				"key":   str("1-64 letters, digits or . _ : - naming the item (one per key per terminal)."),
				"text":  str("One short line."),
				"title": str("Tooltip: more detail, several lines allowed."),
				"tone":  {"type": "string", "enum": []string{"ok", "warn", "bad", "info"}, "description": "How the bar colours it."},
				"click": str("A command line to run in a new terminal on this host when the item is clicked."),
				// Rich parts: only when beagleterm_capabilities reports status.items.rich (an older window shows text alone).
				"icon":  str("Rich: one symbol or emoji shown before the text."),
				"short": str("Rich: the text when the bar is short of room (24 characters)."),
				"long":  str("Rich: the text when the bar has room to spare (160 characters)."),
				"meter": {"type": "object", "description": "Rich: a small bar, value out of max (max defaults to 1).",
					"properties": map[string]any{"value": map[string]any{"type": "number"}, "max": map[string]any{"type": "number"}},
					"required":   []string{"value"}},
				"segments": {"type": "array", "description": "Rich: at most 6 parts shown in place of text, each with its own tone, " +
					"tooltip (title) and click.", "items": map[string]any{"type": "object", "properties": map[string]any{
					"text": map[string]any{"type": "string"}, "tone": map[string]any{"type": "string", "enum": []string{"ok", "warn", "bad", "info"}},
					"title": map[string]any{"type": "string"}, "click": map[string]any{"type": "string"}, "icon": map[string]any{"type": "string"},
					"meter": map[string]any{"type": "object"}}, "required": []string{"text"}}},
				"tooltip": {"type": "array", "description": "Rich: a formatted tooltip in place of title: sections of {heading?, " +
					"rows?: [{label, value?, tone?, meter?}], note?}.", "items": map[string]any{"type": "object"}},
			}, "key", "text"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := statusSetParams(a)
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("status.set", params)
					if err != nil {
						return "", errors.New(statusRefusalText(err))
					}
					return string(r), nil
				})
			},
		},
		{
			Name:        "status_clear",
			Annotations: toTheUser,
			Description: "Remove this terminal's status-bar item key (set with status_set).",
			InputSchema: schema(map[string]map[string]any{"key": str("The item's key.")}, "key"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("status.clear", map[string]any{"key": strArg(a, "key")})
					if err != nil {
						return "", errors.New(statusRefusalText(err))
					}
					return string(r), nil
				})
			},
		},
		{
			Name:        "status_list",
			Description: "Every status-bar item on this host: pushed by terminals (with the owner's processId) and configured by the user in Settings.",
			InputSchema: schema(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					r, err := c.Call("status.list", map[string]any{})
					return string(r), err
				})
			},
		},
	}
}
