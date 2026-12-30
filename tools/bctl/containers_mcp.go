package main

import (
	"bytes"
	"errors"
)

// The container MCP tools: `bctl containers list` and `start` (containers.go). Listing and starting again are for any
// agent; stopping and the setting are the user's and the operator's, so no tool offers them.

func containersMCPTools() []mcpTool {
	return []mcpTool{
		{
			Name: "container_list",
			Description: "The running containers of this host as its session server judges them, and why: used, idle, due (it " +
				"stops it), stays or unproven (can't be told, so it stays). Returns {mode, limit, idleMinutes, groups:[{group, " +
				"containers, state, why, idleMinutes}], stops:[{group, state, at, containers}]}. A stop in state stopped can be " +
				"started again with container_start.",
			InputSchema: schema(map[string]map[string]any{}),
			Annotations: readOnly,
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return containersCall(s, a, "container.list", map[string]any{})
			},
		},
		{
			Name: "container_start",
			Description: "Start a container or compose project that this host's session server stopped because nobody used it, " +
				"before you use it. Returns {group, containers, ready} once its health check passes. Only what the server " +
				"itself stopped can be named (container_list, stops).",
			InputSchema: schema(map[string]map[string]any{
				"name": {"type": "string", "description": "The container's or the compose project's name"},
			}, "name"),
			handler: func(s *mcpServer, a map[string]any) (string, error) {
				return containersCall(s, a, "container.start", map[string]any{"name": strArg(a, "name")})
			},
		},
	}
}

func containersCall(s *mcpServer, a map[string]any, method string, params map[string]any) (string, error) {
	return s.withClient(a, func(c *Client) (string, error) {
		r, err := c.Call(method, params)
		if err != nil {
			return "", errors.New(containersRefusalText(err))
		}
		return string(bytes.TrimSpace(r)), nil
	})
}
