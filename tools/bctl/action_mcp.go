package main

import (
	"encoding/json"
	"errors"
	"fmt"
	"path/filepath"
)

// The UI-action verbs as MCP tools (docs/features/ui-actions.md): the same requests `bctl action` sends.

func actionMCPTools() []mcpTool {
	targets := map[string]any{"type": "array", "items": map[string]any{"type": "string", "enum": actionTargets},
		"description": "Where it appears: palette (Go to), folder (a folder's menu in the file tree/viewer), project " +
			"(a project's menu and screen), worktree (a linked worktree's row), host (a host's sidebar menu)."}
	return []mcpTool{
		{
			Name: "action_register",
			Description: "Add a command to the user's BeagleTerm window menus or command palette, so they can run it with one " +
				"click from a folder, a project, a worktree, a host or the palette. Use when you made a script or workflow the " +
				"user will want to run again from a folder (lint here, open the PR, deploy this) instead of telling them a " +
				"command to type. When chosen, this host's session server runs command (an argv, never a shell line) in that " +
				"folder with BEAGLE_ACTION_PATH/REPO/BRANCH/... set; the script reports back with `bctl action result`. " +
				"Without install it is this terminal's and goes when it ends; install keeps it across restarts.",
			InputSchema: schema(map[string]map[string]any{
				"id":          str("1-64 of a-z 0-9 . _ : - starting with a letter or digit; registering your own id again replaces it."),
				"title":       str("One line, at most 80 characters: what the menu shows."),
				"description": str("Tooltip, at most 300 characters."),
				"targets":     targets,
				"when":        {"type": "string", "enum": actionWhens, "description": "any (default); repo: only on a folder in a git repository; worktree: only on a linked worktree's root."},
				"command":     {"type": "array", "items": map[string]any{"type": "string"}, "description": "argv, 1-32 words; spell a shell out: [\"sh\",\"-c\",\"...\"]."},
				"install":     flag("Keep it across restarts (until removed), not only while this terminal runs."),
			}, "id", "title", "targets", "command"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) { return mcpActionRegister(c, a) })
			},
		},
		{
			Name: "action_list",
			Description: "The commands in the user's BeagleTerm menus and palette on this host (bundled ones like new-agent-here, " +
				"installed ones, and those terminals registered). With path, each says whether it applies to that folder. Use " +
				"before registering one (is it there already?) or to find one to run with action_run.",
			InputSchema: schema(map[string]map[string]any{
				"target": {"type": "string", "enum": actionTargets, "description": "Only actions offered there."},
				"path":   str("An absolute folder on the host: each action carries applicable for it."),
			}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) { return mcpActionList(c, a) })
			},
		},
		{
			Name: "action_run",
			Description: "Run one of the window's menu actions as the user would, from a folder (e.g. new-agent-here to start " +
				"another agent in a fresh worktree). It may ask the user a question in the window. Returns {runId, processId}; " +
				"with wait_seconds, waits for it to end and returns the run with its result (toast, opened terminal, exitCode).",
			InputSchema: schema(map[string]map[string]any{
				"id":           str("The action's id (action_list)."),
				"path":         str("Absolute folder to run it from; omit to run it in the home directory."),
				"wait_seconds": num("Wait up to this long (max 600) for the run to end."),
			}, "id"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) { return mcpActionRun(c, a) })
			},
		},
		{
			Name: "action_remove",
			Description: "Remove a command from the user's menus and palette: your terminal's own, or an installed one. A " +
				"bundled action is hidden, not deleted. Use when the script it runs is gone or the user no longer wants it.",
			InputSchema: schema(map[string]map[string]any{"id": str("The action's id.")}, "id"),
			Annotations: destructive,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return s.withClient(a, func(c *Client) (string, error) {
					id := strArg(a, "id")
					if err := validateActionID(id); err != nil {
						return "", err
					}
					return actionCall(c, "action.remove", map[string]any{"id": id})
				})
			},
		},
	}
}

func actionCall(c caller, method string, params map[string]any) (string, error) {
	r, err := c.Call(method, params)
	if err != nil {
		return "", errors.New(actionRefusalText(err))
	}
	return string(r), nil
}

func mcpActionRegister(c caller, a map[string]any) (string, error) {
	spec := actionSpec{ID: strArg(a, "id"), Title: strArg(a, "title"), Description: strArg(a, "description"),
		When: strArg(a, "when"), Targets: strListArg(a, "targets"), Command: strListArg(a, "command"), Install: boolArg(a, "install")}
	p, err := spec.params()
	if err != nil {
		return "", err
	}
	return actionCall(c, "action.register", p)
}

// mcpPath: an agent's path must be absolute; the MCP server's own working directory means nothing to it.
func mcpPath(a map[string]any) (string, error) {
	p := strArg(a, "path")
	if p != "" && !filepath.IsAbs(p) && !(len(p) > 0 && p[0] == '/') {
		return "", fmt.Errorf("path %q must be absolute", p)
	}
	return p, nil
}

func mcpActionList(c caller, a map[string]any) (string, error) {
	params := map[string]any{}
	if t := strArg(a, "target"); t != "" {
		if !contains(actionTargets, t) {
			return "", errTarget(t)
		}
		params["target"] = t
	}
	p, err := mcpPath(a)
	if err != nil {
		return "", err
	}
	if p != "" {
		params["path"] = p
	}
	return actionCall(c, "action.list", params)
}

func mcpActionRun(c caller, a map[string]any) (string, error) {
	id := strArg(a, "id")
	if err := validateActionID(id); err != nil {
		return "", err
	}
	p, err := mcpPath(a)
	if err != nil {
		return "", err
	}
	ctx := map[string]any{}
	if p != "" {
		ctx["path"] = p
	}
	started, err := actionCall(c, "action.run", map[string]any{"id": id, "context": ctx})
	if err != nil {
		return "", err
	}
	wait := numArg(a, "wait_seconds", 0)
	if wait <= 0 {
		return started, nil
	}
	wait = min(wait, actionMaxWaitMs/1000)
	var r struct {
		RunID string `json:"runId"`
	}
	_ = json.Unmarshal([]byte(started), &r)
	raw, err := c.Call("action.get", map[string]any{"runId": r.RunID, "waitMs": int(wait * 1000)})
	if err != nil {
		return "", errors.New(actionRefusalText(err))
	}
	return string(raw), nil
}
