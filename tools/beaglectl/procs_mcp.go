package main

import (
	"bytes"
	"errors"
)

// The leftover-process MCP tools: `beaglectl procs leftover [--reap]` (procs.go). The daemon owns the rule and the
// clean-up; listing and ending the clear leftovers are for any agent, naming pids is the user's and the operator's.

func procsMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name: "leftover_list",
			Description: "Processes that agents or terminals of this host's BeagleTerm session server left running after they " +
				"ended (a Monitor's tail -F, its grep, an agent's tool shell). Returns {mode, leftovers:[{pid, command, kind, " +
				"reason, terminal, agentSession, rssBytes}]}. kind clear: provably a follower whose reader is gone - the " +
				"server ends these itself in auto mode; uncertain: its owner ended but it may be meant to outlive it.",
			InputSchema: schema(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return procsCall(s, a, "leftover.list", map[string]any{})
			},
		},
		{
			Name: "leftover_reap",
			Description: "End the clear leftover processes now (SIGTERM, then SIGKILL) instead of waiting for the server's own " +
				"sweep. Only what leftover_list calls clear; ending a named process is the user's decision (beaglectl procs " +
				"leftover --reap --pid N from the window or an operator shell). Returns {reaped, skipped}.",
			InputSchema: schema(map[string]map[string]any{}),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return procsCall(s, a, "leftover.reap", map[string]any{})
			},
		},
	}
}

func procsCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := c.Call(method, params)
		if err != nil {
			return "", errors.New(procsRefusalText(err))
		}
		return string(bytes.TrimSpace(r)), nil
	})
}
