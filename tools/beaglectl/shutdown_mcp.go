package main

import (
	"bytes"
	"errors"
)

// The shutdown MCP tools: `beaglectl shutdown status|announce|cancel` (shutdown.go). The daemon owns the plan.
// shutdown_status is for any agent; announce and cancel are the user's and the operator's, and the daemon refuses
// a terminal's agent that calls them.

func shutdownMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name: "shutdown_status",
			Description: "Is this host's BeagleTerm session server about to stop or be replaced? Returns {pending, proceeding, plan} where " +
				"plan has the reason, remainingMs, whenIdle and each terminal's state (working, needs-input, idle). " +
				"When pending, reach a stopping point, save your work and state, and go idle; server.shutdownCancelled " +
				"(events_watch, type server.*) means carry on. You were also told once in your mailbox.",
			InputSchema: schema(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return shutdownCall(s, a, "server.shutdownStatus", map[string]any{})
			},
		},
		{
			Name: "shutdown_announce",
			Description: "Operator and user only - a terminal's agent is refused. Warn every terminal on this host (a mailbox note, " +
				"server.shutdownPending) and start a countdown before the session server stops (or, with replace, is replaced). " +
				"when_idle proceeds as soon as no terminal is working; immediately does not wait. Returns the plan.",
			InputSchema: schema(map[string]map[string]any{
				"reason":        str("Why, in a few words; agents read it."),
				"grace_seconds": num("How long agents are given (default 30, at most 3600)."),
				"when_idle":     flag("Proceed as soon as every terminal is idle or waiting on the user."),
				"immediately":   flag("Do not wait."),
				"replace":       flag("The daemon only announces; the replacer acts when it proceeds."),
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{"action": "stop"}
				if r := strArg(a, "reason"); r != "" {
					params["reason"] = r
				}
				if _, ok := a["grace_seconds"].(float64); ok {
					params["graceSeconds"] = numArg(a, "grace_seconds", 30)
				}
				if boolArg(a, "when_idle") {
					params["whenIdle"] = true
				}
				if boolArg(a, "immediately") {
					params["immediately"] = true
				}
				if boolArg(a, "replace") {
					params["action"] = "replace"
				}
				return shutdownCall(s, a, "server.announceShutdown", params)
			},
		},
		{
			Name: "shutdown_cancel",
			Description: "Operator and user only - a terminal's agent is refused. Cancel the pending shutdown (server.shutdownCancelled). " +
				"Not possible once it is proceeding.",
			InputSchema: schema(map[string]map[string]any{
				"id":     str("The plan's id, when you want to be sure it is that one."),
				"reason": str("Why."),
			}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				params := map[string]any{}
				if id := strArg(a, "id"); id != "" {
					params["id"] = id
				}
				if r := strArg(a, "reason"); r != "" {
					params["reason"] = r
				}
				return shutdownCall(s, a, "server.cancelShutdown", params)
			},
		},
	}
}

func shutdownCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := c.Call(method, params)
		if err != nil {
			return "", errors.New(shutdownRefusalText(err))
		}
		return string(bytes.TrimSpace(r)), nil
	})
}
