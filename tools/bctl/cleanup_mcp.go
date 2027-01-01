package main

import (
	"bytes"
	"errors"
)

// The disk clean-up's MCP tool: `bctl cleanup list` (cleanup.go). Looking is for any agent; a pass, putting a transcript back and
// the setting are the user's and the operator's, so no tool offers them.

func cleanupMCPTools() []mcpTool {
	return []mcpTool{{
		Name: "cleanup_list",
		Description: "What this host's session server would clean up of old Claude transcripts and temporary folders, why each thing " +
			"stays, and what it did. Returns {mode, limit, counts, dueBytes, items:[{kind, path, verdict: due|early|stays|unproven, " +
			"why, bytes}], records:[{id, path, state, changedAt, bytes}], freed}. Pass path to ask about one file or folder. " +
			"Changes nothing.",
		InputSchema: schema(map[string]map[string]any{
			"path":  {"type": "string", "description": "A whole path: only it, what is in it and what it is in"},
			"fresh": {"type": "boolean", "description": "Look at the disk again first"},
		}),
		Annotations: readOnly,
		handler: func(s *mcpServer, a map[string]any) (string, error) {
			params := map[string]any{}
			if path := strArg(a, "path"); path != "" {
				params["path"] = path
			}
			if fresh, _ := a["fresh"].(bool); fresh {
				params["fresh"] = true
			}
			return s.withClient(a, func(c *Client) (string, error) {
				r, err := c.Call("cleanup.list", params)
				if err != nil {
					return "", errors.New(cleanupRefusalText(err))
				}
				return string(bytes.TrimSpace(r)), nil
			})
		},
	}}
}
