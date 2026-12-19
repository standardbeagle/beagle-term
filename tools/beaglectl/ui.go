package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"strings"
)

// The MCP `ui` tool: everything the window shows beside a terminal — editors, viewers, widget panels,
// agent chats, overlays, the dock and browser panels — behind ONE tool whose schema is a protocol
// ({domain, cmd, args}) rather than one tool per verb. Every MCP tool's name, description and schema
// is in an agent's context on every turn; the 43 per-verb tools this replaced cost ~24 KB of it. The
// protocol describes itself instead: {domain:"help"} lists every domain's verbs and arguments, from
// the same tables the CLI uses (windowVerbs, browserVerbs), so the help cannot drift from what runs.

const uiDescription = "Drive the BeagleTerm window from any host: editors, viewers, widget panels, agent chats, " +
	"overlays, dock, browser panels, screenshot. Use instead of cat-ing a file or pasting a diff (editor), or printing a " +
	"localhost URL (browser open forwards the port). Call {domain:\"help\"} first for cmds and args. " +
	"Paths are on this host (relative = cwd). close cmds act on the user's window."

var uiDomains = append(append([]string{}, windowDomains...), "browser")

func uiMCPTool() mcpTool {
	return mcpTool{
		Name:        "ui",
		Description: uiDescription,
		InputSchema: map[string]any{
			"type": "object",
			"properties": map[string]any{
				"domain":    map[string]any{"type": "string", "enum": append(append([]string{}, uiDomains...), "help")},
				"cmd":       map[string]any{"type": "string"},
				"args":      map[string]any{"type": "object"},
				"host":      map[string]any{"type": "string"},
				"timeoutMs": map[string]any{"type": "number"},
			},
			"required": []string{"domain"},
		},
		handler: uiHandle,
		content: uiContent,
	}
}

// uiContent is the ui tool's MCP answer: uiHandle's text, except for window screenshot, whose PNG
// goes back as an image content block so the agent sees the window rather than a base64 string.
func uiContent(s *mcpServer, a map[string]any) ([]map[string]any, error) {
	text, err := uiHandle(s, a)
	if err != nil {
		return nil, err
	}
	if strArg(a, "domain") != "window" || strings.ReplaceAll(strArg(a, "cmd"), "-", "_") != "screenshot" {
		return []map[string]any{{"type": "text", "text": text}}, nil
	}
	return screenshotContent(json.RawMessage(text))
}

// screenshotContent is the image block plus one line saying what it is.
func screenshotContent(reply json.RawMessage) ([]map[string]any, error) {
	png, r, err := decodeScreenshot(reply)
	if err != nil {
		return nil, err
	}
	caption := fmt.Sprintf("BeagleTerm window, %dx%d PNG (%d bytes)", r.Width, r.Height, len(png))
	if r.Desktop != "" {
		caption += ", desktop " + r.Desktop
	}
	return []map[string]any{
		{"type": "text", "text": caption},
		{"type": "image", "mimeType": "image/png", "data": r.PNG},
	}, nil
}

// uiHelp is the protocol's own description: one line per domain, `cmd(args)`, where `*` marks a
// required arg, `id|path` an arg that is either, `ro` a read-only cmd and `!` one that removes
// something from the window. domain "" is every domain.
func uiHelp(domain string) string {
	var b strings.Builder
	if domain == "" {
		b.WriteString("ui {domain, cmd, args}. Legend: x* required, a|b either, ro read-only, ! closes. Paths: this host, relative = cwd.\n")
	}
	for _, d := range uiDomains {
		if domain != "" && d != domain {
			continue
		}
		b.WriteString(d + ":")
		if d == "browser" {
			for _, v := range browserVerbs {
				b.WriteString(" " + uiVerbSig(v.name, v.fields, v.require, false, v.panel, v.ro, v.name == "close"))
			}
			b.WriteString(" " + uiBrowserWatchSig)
		} else {
			for _, v := range windowVerbs {
				if v.domain == d {
					b.WriteString(" " + uiVerbSig(v.name, v.fields, v.require, v.target, false, v.ro, v.destroy))
				}
			}
		}
		if n := uiNotes[d]; n != "" {
			b.WriteString("  (" + n + ")")
		}
		b.WriteString("\n")
	}
	return strings.TrimRight(b.String(), "\n")
}

// uiNotes are the rules a signature cannot show, enforced by windowArgs / browserArgs.
var uiNotes = map[string]string{
	"editor":  "write leaves the buffer unsaved; close refuses unsaved changes (dirty)",
	"panel":   "kind: one of kinds",
	"chat":    "kind: acp|claude; agent (acp only): copilot|agy|opencode|codex|cursor|<ACP command>; permission (acp only): ask|accept-edits|allow-all (allow-all from a terminal asks the user in the window first; declined -> refused)",
	"browser": "click needs ref or selector; panel: id from list/open, omit for newest; watch long-polls lines since the last call",
	"window":  "screenshot returns the window as an image",
}

func uiVerbSig(name string, fields, require []string, target, panel, ro, destroy bool) string {
	req := map[string]bool{}
	for _, r := range require {
		req[r] = true
	}
	var args []string
	if target {
		args = append(args, "id|path*")
	}
	for _, f := range fields {
		if target && (f == "id" || f == "path") {
			continue
		}
		if req[f] {
			f += "*"
		}
		args = append(args, f)
	}
	if panel {
		args = append(args, "panel")
	}
	sig := name + "(" + strings.Join(args, ",") + ")"
	if ro {
		sig += "ro"
	}
	if destroy {
		sig += "!"
	}
	return sig
}

// uiArgs reads the tool's args, which an agent sometimes sends as a JSON string.
func uiArgs(a map[string]any) (map[string]any, error) {
	switch v := a["args"].(type) {
	case nil:
		return map[string]any{}, nil
	case map[string]any:
		return v, nil
	case string:
		if strings.TrimSpace(v) == "" {
			return map[string]any{}, nil
		}
		var m map[string]any
		if err := json.Unmarshal([]byte(v), &m); err != nil {
			return nil, errors.New("args must be an object")
		}
		return m, nil
	}
	return nil, errors.New("args must be an object")
}

// withStaleNote adds to the help, when an upgrade replaced this binary after it started, that it is
// stale: an MCP server outlives the install it was started from, and its help then describes the old
// verbs. One answered `viewer: open(path*,desktop)` days after viewer panels shipped and dropped the
// `panel` an agent sent, so the agent's "open as a panel" opened an overlay.
func withStaleNote(help string) string {
	if note := staleBinaryNote(); note != "" {
		return help + "\n" + note + "."
	}
	return help
}

func uiUnknown(domain, cmd string) error {
	return fmt.Errorf("unknown %s cmd %q. %s", domain, cmd, uiHelp(domain))
}

func uiHandle(s *mcpServer, a map[string]any) (string, error) {
	domain, cmd := strArg(a, "domain"), strings.ReplaceAll(strArg(a, "cmd"), "-", "_")
	if domain == "help" || domain == "" {
		return withStaleNote(uiHelp("")), nil
	}
	known := false
	for _, d := range uiDomains {
		known = known || d == domain
	}
	if !known {
		return "", fmt.Errorf("unknown domain %q. %s", domain, uiHelp(""))
	}
	if cmd == "" || cmd == "help" {
		return withStaleNote(uiHelp(domain)), nil
	}
	args, err := uiArgs(a)
	if err != nil {
		return "", err
	}
	timeoutMs := numArg(a, "timeoutMs", 0)

	if domain == "browser" && cmd == "watch" {
		return uiBrowserWatch(s, a, args)
	}
	if domain == "browser" {
		v := findBrowserVerb(cmd)
		if v == nil {
			return "", uiUnknown(domain, cmd)
		}
		bargs, panel, err := browserArgs(v, args)
		if err != nil {
			return "", err
		}
		if _, ok := bargs["timeoutMs"]; !ok && timeoutMs > 0 {
			for _, f := range v.fields {
				if f == "timeoutMs" {
					bargs["timeoutMs"] = timeoutMs
				}
			}
		}
		r, err := browserCall(v.name, panel, bargs)
		if err != nil {
			msg, _ := describeWindowError(err)
			return "", errors.New(msg)
		}
		return string(r), nil
	}

	v := findWindowVerb(domain, cmd)
	if v == nil {
		return "", uiUnknown(domain, cmd)
	}
	cwd := ""
	if strArg(a, "host") == "" && os.Getenv("BEAGLE_HOST") == "" {
		cwd, _ = os.Getwd()
	}
	wargs, err := windowArgs(v, args, cwd)
	if err != nil {
		return "", err
	}
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := windowCall(c, v.domain, v.name, wargs, timeoutMs)
		if err != nil {
			msg, _ := describeWindowError(err)
			return "", errors.New(msg)
		}
		return string(r), nil
	})
}
