package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
)

// The notice MCP tools: the project's notice queue, as `beaglectl notice post|list` (notice_cli.go).
// The poster is the terminal the agent runs in, which the daemon knows from its token.

const noticeUseWhen = "Use it for whatever must not get lost in your terminal's scrollback: a status update on long " +
	"work, a direct answer to something the user asked, a finished report, and anything the user must do " +
	"(kind action). "

func noticeMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name: "notice_post",
			Description: "Post a notice to this project's notice queue in the BeagleTerm window, where the user sees " +
				"it per project whatever terminal they are looking at. " + noticeUseWhen +
				"kind: update (default; progress, results), answer (a direct reply to the user), action (the user " +
				"must do something — add actions for it). A post with the same key replaces your earlier notice in " +
				"place instead of stacking: give a status that changes a stable key. body is markdown (64 KB); for a " +
				"full report page pass html (or html_file) instead, which opens in the viewer. Returns {notice, replaced}.",
			InputSchema: schema(map[string]map[string]any{
				"title":     str("One line the queue shows (up to 200 characters)."),
				"summary":   str("A one-line TL;DR (up to 200 characters) the rail and inbox show instead of the body. Default: the title."),
				"body":      str("Markdown, up to 64 KB. Not with html."),
				"html":      str("A whole HTML page (up to 1 MB), opened in the viewer. Not with body."),
				"html_file": str("A path to an HTML file on this host, read and sent as html."),
				"kind":      {"type": "string", "enum": noticeKinds, "description": "update (default) | answer | action (the user must act)."},
				"severity":  {"type": "string", "enum": noticeSeverities, "description": "info (default) | warning | error."},
				"category":  str("<tool>.<kind>, lowercase, e.g. kw.verify or ci.build."),
				"key":       str("A stable key (up to 128): posting it again replaces that notice instead of adding one."),
				"project":   str("A project key, name or path. Default: the project of your working directory."),
				"actions": map[string]any{
					"type": "array",
					"description": "Up to 8 buttons: [{id, label, effect}]. id: A-Z a-z 0-9 _ . - (64); label up to 80. " +
						"effect: event (default; the press is reported to you only), open-panel:<id>, " +
						"open-file:<path>[:<line>], command:<command line> (reported to you; the window never runs it). open-file is also opened in the viewer.",
					"items": map[string]any{"type": "object"},
				},
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				p := noticePost{Project: strArg(a, "project"), Kind: strArg(a, "kind"), Severity: strArg(a, "severity"),
					Category: strArg(a, "category"), Key: strArg(a, "key"), Title: strArg(a, "title"),
					Summary: strArg(a, "summary"),
					Body:    strArg(a, "body"), HTML: strArg(a, "html")}
				if f := strArg(a, "html_file"); f != "" {
					if p.HTML != "" {
						return "", errors.New("pass html or html_file, not both")
					}
					b, err := readBounded(os.ReadFile, f, noticeMaxHTML)
					if err != nil {
						return "", err
					}
					p.HTML = string(b)
				}
				raw, ok, err := objArg(a, "actions")
				if err != nil {
					return "", err
				}
				if ok {
					b, _ := json.Marshal(raw)
					if err := json.Unmarshal(b, &p.Actions); err != nil {
						return "", fmt.Errorf("actions must be [{id, label, effect}]: %v", err)
					}
					for i := range p.Actions {
						if p.Actions[i].Effect == "" {
							p.Actions[i].Effect = "event"
						}
					}
				}
				cwd, _ := os.Getwd()
				params, err := p.params(cwd)
				if err != nil {
					return "", err
				}
				return noticeCall(s, a, "notice.post", params)
			},
		},
		{
			Name: "notice_list",
			Description: "List notices in this project's notice queue (newest first): yours and other agents', with " +
				"whether the user has read each and which action they pressed. all: every project on this host.",
			InputSchema: schema(map[string]map[string]any{
				"project": str("A project key, name or path. Default: the project of your working directory."),
				"all":     flag("Every project on this host."),
				"unread":  flag("Only notices the user has not read."),
				"limit":   num("At most this many (1-500)."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				cwd, _ := os.Getwd()
				params := map[string]any{"cwd": cwd}
				if p := strArg(a, "project"); p != "" {
					params["project"] = p
				}
				if boolArg(a, "all") {
					params["all"] = true
				}
				if boolArg(a, "unread") {
					params["unread"] = true
				}
				if n := numArg(a, "limit", 0); n > 0 {
					if n > noticeMaxListed {
						n = noticeMaxListed
					}
					params["limit"] = int(n)
				}
				return noticeCall(s, a, "notice.list", params)
			},
		},
	}
}

func noticeCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := c.Call(method, params)
		if err != nil {
			return "", errors.New(noticeRefusalText(err))
		}
		return string(r), nil
	})
}
